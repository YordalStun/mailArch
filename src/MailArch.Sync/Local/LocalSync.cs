using System.Security.Cryptography;
using MailArch.Core;
using MailArch.Core.Storage;

namespace MailArch.Sync.Local;

/// <summary>A local source cannot be read at all (missing folder or profile). Not retried.</summary>
public sealed class LocalSourceException(string message) : Exception(message);

/// <summary>
/// Backs up mail from disk: a Thunderbird account's folders, or MBOX / Maildir / .eml files.
/// Each message is tracked by a hash of its bytes, so the same message is never stored twice,
/// flag changes are picked up, and messages that disappear are marked deleted (never removed).
/// </summary>
public sealed class LocalSync(MailArchive archive, SyncOptions options)
{
    /// <summary>Test hook: how long the files must be unchanged before Thunderbird is considered done.</summary>
    internal TimeSpan QuietPeriod { get; init; } = TimeSpan.FromSeconds(45);

    public async Task SyncAsync(Account account, AccountProgress p, RunProgress run, CancellationToken ct)
    {
        var o = account.Local ?? throw new LocalSourceException("This account has no folder to read. Edit it and choose one.");
        if (account.Provider == ProviderKind.Thunderbird)
            await PrepareThunderbirdAsync(account, o, p, run, ct);

        if (!Directory.Exists(o.Path) && !File.Exists(o.Path))
            throw new LocalSourceException(account.Provider == ProviderKind.Thunderbird
                ? $"Thunderbird's mail folder for this account is missing ({o.Path}). Was the account removed from Thunderbird?"
                : $"{o.Path} does not exist. Is the drive connected?");

        p.State = AccountState.Syncing;
        var excluded = new HashSet<string>(account.ExcludedFolders, StringComparer.OrdinalIgnoreCase);
        var folders = LocalStore.FindFolders(o.Path).Where(f => !excluded.Contains(f.Path)).ToList();
        p.FolderCount = folders.Count;
        run.Log($"{account.Name}: reading {folders.Count:N0} folder{(folders.Count == 1 ? "" : "s")} from {o.Path}");

        var empty = new List<string>();
        for (var i = 0; i < folders.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            p.FolderIndex = i;
            p.Folder = folders[i].Name;
            p.Done = p.Total = 0;
            await SyncFolderAsync(account, folders[i], p, run, ct);
            if (folders[i].Signature().size <= 0) empty.Add(folders[i].Name);
        }
        p.FolderIndex = folders.Count;

        // Folders removed on disk: their messages are marked deleted, as with a server.
        if (folders.Count > 0)
        {
            var present = new HashSet<string>(folders.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var gone in archive.GetFolders(account.Id).Where(f => !present.Contains(f.Path) && !excluded.Contains(f.Path)))
            {
                var keys = archive.GetRemoteKeyFlags(gone.Id).Keys;
                if (keys.Count > 0) Interlocked.Add(ref p.DeletedOnServer, archive.MarkDeletedOnServer(gone.Id, keys));
            }
        }
        archive.Checkpoint();

        if (account.Provider == ProviderKind.Thunderbird && empty.Count > 0)
            run.Log($"{account.Name}: no messages saved on this PC for {string.Join(", ", empty)}. If these folders have mail, " +
                    "tick them in Thunderbird: Account Settings > Synchronization & Storage > Advanced.");
    }

    private async Task SyncFolderAsync(Account account, LocalFolder lf, AccountProgress p, RunProgress run, CancellationToken ct)
    {
        var f = archive.UpsertFolder(account.Id, lf.Path, lf.Name, lf.Role);
        var before = lf.Signature();
        // Unchanged since the last backup: nothing to read. (uidvalidity/uidnext hold the folder's size and time.)
        if (f.LastSync != null && f.UidValidity == before.size && f.UidNext == before.ticks)
        {
            p.Detail = "Unchanged";
            return;
        }

        var known = archive.GetRemoteKeyFlags(f.Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int checkedCount = 0, partial = 0, since = 0;
        LocalMessage? last = null;
        string? lastKey = null;

        foreach (var m in LocalStore.Read(lf, ct))
        {
            await options.Pause.WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            checkedCount++;
            if (checkedCount % 200 == 0) p.Detail = $"{checkedCount:N0} messages checked";
            if (m.Expunged) continue;
            if (m.Partial) { partial++; continue; }

            var key = Key(m.Raw);
            seen.Add(key);
            if (m.IsLastInFile) { last = m; lastKey = key; continue; } // decided below, once we know the file is stable
            Store(account, f, known, key, m, p);
            if (++since >= options.CheckpointEveryMessages)
            {
                archive.Checkpoint();
                since = 0;
            }
        }

        var after = lf.Signature();
        var stable = after == before;
        // The last message of an MBOX file may have been half written while we read. Keep it
        // only if the file did not change; otherwise the next backup picks it up whole.
        if (last != null && (stable || known.ContainsKey(lastKey!)))
            Store(account, f, known, lastKey!, last, p);
        else if (last != null)
            seen.Remove(lastKey!);

        if (stable)
        {
            var gone = known.Keys.Where(k => !seen.Contains(k)).ToList();
            if (gone.Count > 0) Interlocked.Add(ref p.DeletedOnServer, archive.MarkDeletedOnServer(f.Id, gone));
            f.UidValidity = after.size;
            f.UidNext = after.ticks;
        }
        else
        {
            // Changed while reading: read it again next time, and do not judge what was deleted.
            f.UidValidity = f.UidNext = 0;
            run.Log($"{account.Name}: {lf.Name} changed while it was being read; it is read again next backup.");
        }
        if (partial > 0)
            run.Log($"{account.Name}: {partial:N0} message{(partial == 1 ? "" : "s")} in {lf.Name} only partly downloaded by Thunderbird; skipped for now.");

        f.LastSync = DateTimeOffset.UtcNow;
        archive.SaveFolderState(f);
        archive.Checkpoint();
        p.Detail = $"{checkedCount:N0} messages checked";
    }

    private void Store(Account account, Folder f, Dictionary<string, MailFlags> known, string key, LocalMessage m, AccountProgress p)
    {
        if (known.TryGetValue(key, out var flags))
        {
            if (flags != m.Flags)
            {
                archive.UpdateFlags(f.Id, key, m.Flags);
                known[key] = m.Flags;
                Interlocked.Increment(ref p.FlagChanges);
            }
            return;
        }
        if (options.MaxMessageBytes > 0 && m.Raw.Length > options.MaxMessageBytes) return;
        Interlocked.Add(ref p.BytesDownloaded, m.Raw.Length);
        var r = archive.StoreMessage(account.Id, f.Id, 0, 0, key, m.Raw, m.Flags, null);
        known[key] = m.Flags;
        if (r.NewMessage) Interlocked.Increment(ref p.NewMessages);
        else Interlocked.Increment(ref p.Linked);
        Interlocked.Add(ref p.BytesWritten, r.BytesWritten);
    }

    /// <summary>Identity of a message within a folder: a hash of its exact bytes.</summary>
    public static string Key(byte[] raw) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(raw));

    // ───────────────────────── Thunderbird ─────────────────────────

    private async Task PrepareThunderbirdAsync(Account account, LocalSourceOptions o, AccountProgress p, RunProgress run, CancellationToken ct)
    {
        var profile = o.ProfilePath;
        if (string.IsNullOrEmpty(profile) || !Directory.Exists(profile))
            throw new LocalSourceException("The Thunderbird profile for this account was not found. Edit the account and pick it again.");

        p.State = AccountState.Connecting;
        var changed = o.ManageSettings && !string.IsNullOrEmpty(o.ServerKey) && ThunderbirdControl.ApplySettings(profile, o.ServerKey);
        if (changed) run.Log($"{account.Name}: set Thunderbird to keep every message of this account on this PC");

        var running = ThunderbirdControl.IsRunning(profile);
        var exe = ThunderbirdControl.FindExe();
        var wantRestart = running && (o.RestartToSync || (changed && o.ManageSettings));

        if (wantRestart)
        {
            p.Detail = "Closing Thunderbird to refresh it";
            if (await ThunderbirdControl.CloseAsync(profile, ct)) running = false;
            else run.Log($"{account.Name}: Thunderbird did not close (it may be asking about an unsaved message), so its current copy is used.");
        }

        var started = false;
        if (!running && (o.StartApp || wantRestart))
        {
            if (exe == null)
                run.Log($"{account.Name}: Thunderbird is not installed in the usual place, so it was not started. Using the mail it already saved.");
            else
            {
                p.Detail = "Starting Thunderbird";
                started = await ThunderbirdControl.StartAsync(exe, profile, ct);
                run.Log(started ? $"{account.Name}: started Thunderbird" : $"{account.Name}: Thunderbird did not start in time");
            }
        }
        else if (!running)
            run.Log($"{account.Name}: Thunderbird is not running; using the mail it last saved.");

        if (started || running)
        {
            // Give Thunderbird time to check for and download new mail, then read once it settles.
            var max = TimeSpan.FromMinutes(Math.Clamp(o.WaitMinutes, 0, 240));
            if (max > TimeSpan.Zero)
            {
                p.Detail = "Waiting for Thunderbird to download mail";
                var settled = await ThunderbirdControl.WaitForQuietAsync(o.Path, QuietPeriod, max,
                    t => p.Detail = $"Waiting for Thunderbird to download mail ({t:m\\:ss})", ct);
                if (!settled)
                    run.Log($"{account.Name}: Thunderbird was still downloading after {max.TotalMinutes:0} minutes; backing up what it has so far.");
            }
        }

        if (o.ManageSettings && !string.IsNullOrEmpty(o.ServerKey) && !ThunderbirdControl.SettingsApplied(profile, o.ServerKey) && !started && !wantRestart)
            run.Log($"{account.Name}: Thunderbird picks up MailArch's sync settings the next time it starts.");
    }
}
