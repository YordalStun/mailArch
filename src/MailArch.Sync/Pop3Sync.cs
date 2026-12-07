using MailArch.Core;
using MailArch.Core.Storage;
using MailKit.Net.Pop3;

namespace MailArch.Sync;

/// <summary>
/// POP3 backup of the inbox, keyed by UIDL. Nothing is ever deleted from the server.
/// </summary>
public sealed class Pop3Sync(MailArchive archive, SyncOptions options)
{
    public async Task SyncAsync(Account account, MailCredentials creds, AccountProgress p, RunProgress run, CancellationToken ct)
    {
        p.State = AccountState.Connecting;
        p.Detail = "Connecting";
        using var client = await Connect.Pop3Async(account, creds, ct);
        if (!client.SupportsUids)
            throw new NotSupportedException("This POP3 server does not support UIDL, so messages cannot be tracked between backups.");

        p.State = AccountState.Syncing;
        p.FolderCount = 1;
        p.FolderIndex = 0;
        p.Folder = "Inbox";
        var f = archive.UpsertFolder(account.Id, "INBOX", "Inbox", FolderRole.Inbox);

        var uids = client.Count == 0 ? new List<string>() : (await client.GetMessageUidsAsync(ct)).ToList();
        var sizes = client.Count == 0 ? new List<long>() : (await client.GetMessageSizesAsync(ct)).ToList();
        var known = archive.GetKnownRemoteKeys(f.Id);
        var onServer = new HashSet<string>(uids, StringComparer.Ordinal);

        var gone = known.Where(k => !onServer.Contains(k)).ToList();
        if (gone.Count > 0) Interlocked.Add(ref p.DeletedOnServer, archive.MarkDeletedOnServer(f.Id, gone));

        var fresh = Enumerable.Range(0, uids.Count).Where(i => !known.Contains(uids[i])).Reverse().ToList();
        run.Log($"{account.Name}: connected (POP3), {uids.Count:N0} on server, {fresh.Count:N0} new");
        p.Total = fresh.Count;
        p.Detail = fresh.Count > 0 ? "Downloading" : "Up to date";

        var since = 0;
        foreach (var i in fresh)
        {
            await options.Pause.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (options.MaxMessageBytes > 0 && i < sizes.Count && sizes[i] > options.MaxMessageBytes)
            {
                p.Done++;
                continue;
            }
            byte[] raw;
            using (var stream = await client.GetStreamAsync(i, false, ct))
            using (var ms = new MemoryStream())
            {
                await stream.CopyToAsync(ms, ct);
                raw = ms.ToArray();
            }
            Interlocked.Add(ref p.BytesDownloaded, raw.Length);
            var r = archive.StoreMessage(account.Id, f.Id, 0, 0, uids[i], raw, MailFlags.None, null);
            if (r.NewMessage) Interlocked.Increment(ref p.NewMessages);
            else Interlocked.Increment(ref p.Linked);
            Interlocked.Add(ref p.BytesWritten, r.BytesWritten);
            p.Done++;
            if (++since >= options.CheckpointEveryMessages)
            {
                archive.Checkpoint();
                since = 0;
            }
        }

        f.LastSync = DateTimeOffset.UtcNow;
        archive.SaveFolderState(f);
        archive.Checkpoint();
        p.FolderIndex = 1;
        await client.DisconnectAsync(true, ct);
    }
}
