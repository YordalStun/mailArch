using MailArch.Core;
using MailArch.Core.Storage;
using MailKit;
using MailKit.Net.Imap;

namespace MailArch.Sync;

/// <summary>
/// Incremental IMAP backup of every folder of one account.
/// Per folder: list server UIDs, mark vanished ones as deleted on server, refresh flags
/// (only changes when the server supports CONDSTORE), then download what is new, newest first.
/// A message already archived from another folder (same Message-ID and size, e.g. a Gmail label)
/// is linked instead of downloaded again.
/// </summary>
public sealed class ImapSync(MailArchive archive, SyncOptions options)
{
    private const int FetchBatch = 250;

    public async Task SyncAsync(Account account, MailCredentials creds, AccountProgress p, RunProgress run, CancellationToken ct)
    {
        p.State = AccountState.Connecting;
        p.Detail = "Connecting";
        using var client = await Connect.ImapAsync(account, creds, ct);
        var gmail = client.Capabilities.Contains(ImapCapability.GMailExt1);

        var folders = await ListFoldersAsync(client, ct);
        folders = folders.Where(f => !account.ExcludedFolders.Contains(f.folder.FullName, StringComparer.OrdinalIgnoreCase)).ToList();
        // All Mail first: every Gmail label folder can then be linked instead of downloaded.
        folders = folders.OrderBy(f => f.role == FolderRole.All ? 0 : f.role == FolderRole.Inbox ? 1 : f.role == FolderRole.None ? 3 : 2)
            .ThenBy(f => f.folder.FullName, StringComparer.OrdinalIgnoreCase).ToList();

        run.Log($"{account.Name}: connected, {folders.Count} folders{(gmail ? ", Gmail" : "")}" +
                (client.Capabilities.Contains(ImapCapability.CondStore) ? ", CONDSTORE on" : ""));
        p.FolderCount = folders.Count;
        p.State = AccountState.Syncing;

        for (var i = 0; i < folders.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            p.FolderIndex = i;
            p.Folder = folders[i].folder.FullName;
            await SyncFolderAsync(client, account, folders[i].folder, folders[i].role, gmail, p, run, ct);
        }
        p.FolderIndex = folders.Count;
        await client.DisconnectAsync(true, ct);
    }

    private static async Task<List<(IMailFolder folder, FolderRole role)>> ListFoldersAsync(ImapClient client, CancellationToken ct)
    {
        var seen = new Dictionary<string, IMailFolder>(StringComparer.Ordinal);
        if (client.Inbox != null) seen[client.Inbox.FullName] = client.Inbox;
        foreach (var ns in client.PersonalNamespaces)
            foreach (var f in await client.GetFoldersAsync(ns, false, ct))
                seen.TryAdd(f.FullName, f);
        return seen.Values
            .Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect) && !f.Attributes.HasFlag(FolderAttributes.NonExistent))
            .Select(f => (f, f == client.Inbox ? FolderRole.Inbox : RoleOf(f.Attributes)))
            .ToList();
    }

    public static FolderRole RoleOf(FolderAttributes a) =>
        a.HasFlag(FolderAttributes.All) ? FolderRole.All :
        a.HasFlag(FolderAttributes.Sent) ? FolderRole.Sent :
        a.HasFlag(FolderAttributes.Drafts) ? FolderRole.Drafts :
        a.HasFlag(FolderAttributes.Junk) ? FolderRole.Junk :
        a.HasFlag(FolderAttributes.Trash) ? FolderRole.Trash :
        a.HasFlag(FolderAttributes.Archive) ? FolderRole.Archive :
        a.HasFlag(FolderAttributes.Flagged) ? FolderRole.Flagged :
        a.HasFlag(FolderAttributes.Important) ? FolderRole.Important :
        FolderRole.None;

    public static MailFlags MapFlags(MessageFlags? f, IReadOnlyCollection<string>? keywords)
    {
        var r = MailFlags.None;
        if (f is { } v)
        {
            if (v.HasFlag(MessageFlags.Seen)) r |= MailFlags.Seen;
            if (v.HasFlag(MessageFlags.Answered)) r |= MailFlags.Answered;
            if (v.HasFlag(MessageFlags.Flagged)) r |= MailFlags.Flagged;
            if (v.HasFlag(MessageFlags.Deleted)) r |= MailFlags.Deleted;
            if (v.HasFlag(MessageFlags.Draft)) r |= MailFlags.Draft;
        }
        if (keywords != null && keywords.Contains("$Forwarded")) r |= MailFlags.Forwarded;
        return r;
    }

    private async Task SyncFolderAsync(ImapClient client, Account account, IMailFolder folder, FolderRole role, bool gmail,
        AccountProgress p, RunProgress run, CancellationToken ct)
    {
        p.Detail = "Checking";
        p.Done = 0;
        p.Total = 0;
        await folder.OpenAsync(FolderAccess.ReadOnly, ct);
        var f = archive.UpsertFolder(account.Id, folder.FullName, folder.Name, role);
        long validity = folder.UidValidity;
        var reset = f.UidValidity != 0 && f.UidValidity != validity;
        if (reset) run.Log($"{account.Name}: {folder.FullName} was renumbered by the server, re-checking all messages");

        var known = archive.GetKnownUids(f.Id, validity);
        var server = folder.Count == 0 ? new List<UniqueId>() : (await folder.SearchAsync(MailKit.Search.SearchQuery.All, ct)).ToList();
        var serverSet = new HashSet<long>(server.Select(u => (long)u.Id));

        var gone = known.Keys.Where(k => !serverSet.Contains(k)).ToList();
        if (gone.Count > 0)
        {
            var n = archive.MarkDeletedOnServer(f.Id, validity, gone);
            Interlocked.Add(ref p.DeletedOnServer, n);
        }

        var extra = gmail ? MessageSummaryItems.GMailLabels : MessageSummaryItems.None;

        // Flag changes on messages we already have.
        var stillThere = known.Keys.Where(serverSet.Contains).ToList();
        if (stillThere.Count > 0)
        {
            var condstore = client.Capabilities.Contains(ImapCapability.CondStore) && f.HighestModSeq > 0 && !reset && folder.HighestModSeq > 0;
            if (!(condstore && folder.HighestModSeq == (ulong)f.HighestModSeq))
            {
                var req = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | extra);
                if (condstore) req.ChangedSince = (ulong)f.HighestModSeq;
                foreach (var chunk in stillThere.Chunk(5000))
                {
                    var ids = chunk.Select(u => new UniqueId((uint)u)).ToList();
                    foreach (var s in await folder.FetchAsync(ids, req, ct))
                    {
                        var flags = MapFlags(s.Flags, s.Keywords);
                        var uid = (long)s.UniqueId.Id;
                        if (known.TryGetValue(uid, out var old) && old != flags)
                        {
                            archive.UpdateFlags(f.Id, validity, uid, flags, Labels(s));
                            Interlocked.Increment(ref p.FlagChanges);
                        }
                    }
                }
            }
        }

        // New messages, newest first.
        var fresh = server.Where(u => !known.ContainsKey(u.Id)).OrderByDescending(u => u.Id).ToList();
        p.Total = fresh.Count;
        p.Detail = fresh.Count > 0 ? "Downloading" : "Up to date";
        var sinceCheckpoint = 0;
        long bytesSinceCheckpoint = 0;
        var summaryReq = new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.InternalDate |
                                          MessageSummaryItems.Size | MessageSummaryItems.Envelope | extra);

        foreach (var batch in fresh.Chunk(FetchBatch))
        {
            var summaries = (await folder.FetchAsync(batch, summaryReq, ct)).OrderByDescending(s => s.UniqueId.Id);
            foreach (var s in summaries)
            {
                await options.Pause.WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                var uid = (long)s.UniqueId.Id;
                var flags = MapFlags(s.Flags, s.Keywords);
                var size = (long)(s.Size ?? 0);

                if (options.MaxMessageBytes > 0 && size > options.MaxMessageBytes)
                {
                    run.Log($"{account.Name}: skipped a {size / 1048576.0:F0} MB message in {folder.FullName} (over the size limit)");
                    p.Done++;
                    continue;
                }

                var mid = s.Envelope?.MessageId;
                if (!string.IsNullOrEmpty(mid) && size > 0 &&
                    archive.TryLinkExisting(account.Id, mid, size, f.Id, validity, uid, flags, Labels(s)))
                {
                    Interlocked.Increment(ref p.Linked);
                    p.Done++;
                    continue;
                }

                byte[] raw;
                using (var stream = await folder.GetStreamAsync(s.UniqueId, string.Empty, ct))
                using (var ms = new MemoryStream(size > 0 ? (int)Math.Min(size, int.MaxValue) : 4096))
                {
                    await stream.CopyToAsync(ms, ct);
                    raw = ms.ToArray();
                }
                Interlocked.Add(ref p.BytesDownloaded, raw.Length);

                var r = archive.StoreMessage(account.Id, f.Id, validity, uid, null, raw, flags, s.InternalDate, Labels(s));
                if (r.NewMessage) Interlocked.Increment(ref p.NewMessages);
                else Interlocked.Increment(ref p.Linked);
                Interlocked.Add(ref p.BytesWritten, r.BytesWritten);
                p.Done++;

                bytesSinceCheckpoint += raw.Length;
                if (++sinceCheckpoint >= options.CheckpointEveryMessages || bytesSinceCheckpoint >= options.CheckpointEveryBytes)
                {
                    archive.Checkpoint();
                    sinceCheckpoint = 0;
                    bytesSinceCheckpoint = 0;
                }
            }
        }

        f.UidValidity = validity;
        f.UidNext = folder.UidNext?.Id ?? 0;
        f.HighestModSeq = (long)folder.HighestModSeq;
        f.LastSync = DateTimeOffset.UtcNow;
        archive.SaveFolderState(f);
        if (reset) archive.RetireOldUidValidity(f.Id, validity);
        archive.Checkpoint();
        await folder.CloseAsync(false, ct);
    }

    private static string? Labels(IMessageSummary s) =>
        s.GMailLabels is { Count: > 0 } l ? string.Join(",", l) : null;
}
