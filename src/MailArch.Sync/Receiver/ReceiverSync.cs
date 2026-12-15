using MailArch.Core;
using MailArch.Core.Storage;

namespace MailArch.Sync.Receiver;

/// <summary>
/// Collects the mail forwarded to one address from the Cloudflare receiver, archives it (unwrapping
/// forwarded attachments where that is right), and then deletes it from Cloudflare.
/// A message is only deleted there after the archive has committed it, so a crash or a lost
/// connection never loses mail: it is simply collected again and recognised as already archived.
/// </summary>
public sealed class ReceiverSync(MailArchive archive, SyncOptions options, HttpClient? http = null)
{
    public async Task SyncAsync(Account account, MailCredentials creds, AccountProgress p, RunProgress run, CancellationToken ct)
    {
        var o = account.Receiver ?? new ReceiverOptions();
        if (string.IsNullOrWhiteSpace(account.Email))
            throw new ReceiverException("This account has no receiving address. Edit it and enter one.");

        p.State = AccountState.Connecting;
        p.Detail = "Contacting the receiver";
        var client = new ReceiverClient(account.Host, creds.Secret, http);
        var items = await client.ListAsync(account.Email, ct);

        p.State = AccountState.Syncing;
        p.FolderCount = 1;
        p.FolderIndex = 0;
        p.Folder = "Inbox";
        p.Total = items.Count;
        p.Detail = items.Count == 0 ? "Nothing new" : "Collecting";
        var inbox = archive.UpsertFolder(account.Id, "INBOX", "Inbox", FolderRole.Inbox);
        // Collected mail can sit in any of this account's folders (one per forwarding mailbox).
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in archive.GetFolders(account.Id).Append(inbox).DistinctBy(x => x.Id))
            known.UnionWith(archive.GetRemoteKeyFlags(folder.Id).Keys);
        var folders = new Dictionary<string, Folder>(StringComparer.Ordinal) { ["INBOX"] = inbox };
        run.Log($"{account.Name}: {items.Count:N0} message{(items.Count == 1 ? "" : "s")} waiting on the receiver for {account.Email}");

        var toDelete = new List<string>();
        int unwrapped = 0, inline = 0;
        var added = new List<ForwardSource>();
        foreach (var item in items)
        {
            await options.Pause.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (known.Contains(item.Key))
            {
                // Archived earlier but not yet removed from Cloudflare (or kept there on purpose).
                if (!o.KeepOnReceiver) toDelete.Add(item.Key);
                p.Done++;
                continue;
            }
            if (options.MaxMessageBytes > 0 && item.Size > options.MaxMessageBytes)
            {
                run.Log($"{account.Name}: skipped a {item.Size / 1048576.0:0.#} MB message (over the size limit); it stays on the receiver.");
                p.Done++;
                continue;
            }

            var raw = await client.GetRawAsync(item.Key, ct);
            if (raw == null)
            {
                // Deleted already (KV lists a removed key for up to a minute); nothing to archive.
                p.Done++;
                continue;
            }
            Interlocked.Add(ref p.BytesDownloaded, raw.Length);
            var c = ForwardClassifier.Classify(raw, o, item.From, account.Email);
            if (c.Kind == ForwardKind.Unwrapped) unwrapped++;
            if (c.Kind == ForwardKind.InlineForward) inline++;

            var source = c.Source;
            if (source == null && c.Mailbox != null && o.AddNewSources)
            {
                // First mail through a new mailbox: list it, so it gets a folder and can be given its own handling.
                source = new ForwardSource { Address = c.Mailbox };
                o.Sources.Add(source);
                added.Add(source);
                account.Receiver = o;
                archive.SaveAccount(account);
            }
            var f = Target(source);
            p.Folder = f.Name;

            for (var i = 0; i < c.Messages.Count; i++)
            {
                var key = i == 0 ? item.Key : $"{item.Key}#{i}";
                var r = archive.StoreMessage(account.Id, f.Id, 0, 0, key, c.Messages[i], MailFlags.None, item.Received ?? item.Uploaded);
                if (r.NewMessage) Interlocked.Increment(ref p.NewMessages);
                else Interlocked.Increment(ref p.Linked);
                Interlocked.Add(ref p.BytesWritten, r.BytesWritten);
            }
            known.Add(item.Key);
            if (!o.KeepOnReceiver) toDelete.Add(item.Key);
            p.Done++;

            if (toDelete.Count >= 100)
                await CommitAndDeleteAsync(client, toDelete, ct);
        }
        await CommitAndDeleteAsync(client, toDelete, ct);

        foreach (var f in folders.Values)
        {
            f.LastSync = DateTimeOffset.UtcNow;
            archive.SaveFolderState(f);
        }
        archive.Checkpoint();
        p.FolderIndex = 1;
        foreach (var a in added)
            run.Log($"{account.Name}: mail now also arrives through {a.Address}; added it to this account's mailboxes. " +
                    "Edit the account to name it or choose how it forwards.");
        if (unwrapped > 0) run.Log($"{account.Name}: {unwrapped:N0} forwarded-as-attachment message{(unwrapped == 1 ? "" : "s")} unwrapped to the original email.");
        if (inline > 0)
            run.Log($"{account.Name}: {inline:N0} message{(inline == 1 ? " was" : "s were")} forwarded inline (FW:), so only a quoted copy arrived. " +
                    "Change the forwarding rule to Redirect or Forward as attachment to archive originals.");

        Folder Target(ForwardSource? src)
        {
            if (src == null || !o.FolderPerSource) return inbox;
            var path = "from/" + src.Address.Trim().ToLowerInvariant();
            if (!folders.TryGetValue(path, out var folder))
                folders[path] = folder = archive.UpsertFolder(account.Id, path, src.DisplayName, FolderRole.None);
            return folder;
        }
    }

    private async Task CommitAndDeleteAsync(ReceiverClient client, List<string> keys, CancellationToken ct)
    {
        archive.Checkpoint(); // archived for good before anything is removed from Cloudflare
        if (keys.Count == 0) return;
        await client.DeleteAsync(keys, ct);
        keys.Clear();
    }

    public static async Task<string> TestAsync(Account account, MailCredentials creds, CancellationToken ct, HttpClient? http = null)
    {
        var info = await new ReceiverClient(account.Host, creds.Secret, http).InfoAsync(ct);
        var mine = info.Addresses.FirstOrDefault(a => string.Equals(a.Address, account.Email.Trim(), StringComparison.OrdinalIgnoreCase));
        var total = info.Addresses.Sum(a => a.Count);
        return $"Connected to the receiver. {mine?.Count ?? 0:N0} message{((mine?.Count ?? 0) == 1 ? "" : "s")} waiting for {account.Email}, {total:N0} in all.";
    }
}
