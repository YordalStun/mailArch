using System.Text;
using MailArch.Core;
using MailArch.Core.Storage;
using MailArch.Sync;
using MailArch.Sync.Local;

namespace MailArch.Tests;

/// <summary>Thunderbird / MBOX / Maildir import.</summary>
public sealed class LocalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailarch-local-" + Guid.NewGuid().ToString("N"));
    private readonly MailArchive _archive;
    private readonly BackupEngine _engine;

    public LocalTests()
    {
        Directory.CreateDirectory(_dir);
        _archive = MailArchive.Open(Path.Combine(_dir, "archive"));
        var creds = new CredentialService(new PlainSecretProtector(), new OAuthClient(new HttpClient()), _archive);
        _engine = new BackupEngine(_archive, creds, () => new AppSettings()) { RetryDelays = [] };
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static byte[] Msg(string subject, string body = "Hello.", string? extraLine = null)
    {
        if (extraLine == null) return TestMail.Bytes(TestMail.Simple("ann@example.com", subject, body));
        // Written by hand so the tricky line really starts the line (MimeKit would encode it).
        return Encoding.ASCII.GetBytes(
            $"From: Ann <ann@example.com>\r\nTo: me@example.com\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@example.com>\r\n" +
            $"Date: Mon, 07 Dec 2026 10:00:00 +0000\r\nContent-Type: text/plain\r\n\r\n{body}\r\n{extraLine}\r\nBye.\r\n");
    }

    /// <summary>Writes an MBOX the way Thunderbird does: separator, X-Mozilla headers, escaped From lines, blank line after.</summary>
    private static byte[] ThunderbirdMbox(params (byte[] raw, int status)[] messages)
    {
        var ms = new MemoryStream();
        foreach (var (raw, status) in messages)
        {
            ms.Write("From - Mon Dec 07 10:00:00 2026\r\n"u8);
            ms.Write(Encoding.ASCII.GetBytes($"X-Mozilla-Status: {status:X4}\r\nX-Mozilla-Status2: 00000000\r\nX-Mozilla-Keys:                    \r\n"));
            var text = Encoding.Latin1.GetString(raw);
            var escaped = string.Join("\n", text.Split('\n').Select(l => l.TrimStart('>').StartsWith("From ") ? ">" + l : l));
            ms.Write(Encoding.Latin1.GetBytes(escaped));
            ms.Write("\r\n"u8);
        }
        return ms.ToArray();
    }

    [Fact]
    public void Thunderbird_mbox_gives_back_the_exact_original_messages_and_flags()
    {
        var a = Msg("First");
        var b = Msg("Second", "A line follows.", "From here on it is tricky");
        var c = Msg("Deleted in Thunderbird");
        var d = Msg("Already escaped", "x", ">From the archive");
        var file = Path.Combine(_dir, "INBOX");
        File.WriteAllBytes(file, ThunderbirdMbox((a, 0x0001 | 0x0004), (b, 0x0002), (c, 0x0009), (d, 0x1000)));

        var read = LocalStore.ReadMbox(file).ToList();
        Assert.Equal(4, read.Count);
        Assert.Equal(a, read[0].Raw);
        Assert.Equal(MailFlags.Seen | MailFlags.Flagged, read[0].Flags);
        Assert.Equal(b, read[1].Raw);
        Assert.Equal(MailFlags.Answered, read[1].Flags);
        Assert.True(read[2].Expunged);
        Assert.Equal(d, read[3].Raw);
        Assert.Equal(MailFlags.Forwarded, read[3].Flags);
        Assert.True(read[3].IsLastInFile);
        Assert.False(read[2].IsLastInFile);
    }

    [Fact]
    public void Finds_thunderbird_folders_subfolders_maildirs_and_eml_files()
    {
        var root = Path.Combine(_dir, "ImapMail", "outlook.office365.com");
        Directory.CreateDirectory(Path.Combine(root, "INBOX.sbd"));
        File.WriteAllBytes(Path.Combine(root, "INBOX"), ThunderbirdMbox((Msg("x"), 0)));
        File.WriteAllBytes(Path.Combine(root, "INBOX.msf"), "// mork"u8.ToArray());
        File.WriteAllBytes(Path.Combine(root, "Junk"), []);
        File.WriteAllBytes(Path.Combine(root, "Junk.msf"), []);
        File.WriteAllBytes(Path.Combine(root, "Sent"), ThunderbirdMbox((Msg("y"), 0)));
        File.WriteAllBytes(Path.Combine(root, "INBOX.sbd", "Receipts"), ThunderbirdMbox((Msg("z"), 0)));
        File.WriteAllText(Path.Combine(root, "msgFilterRules.dat"), "version=\"9\"");
        File.WriteAllText(Path.Combine(root, "notes"), "not mail");
        Directory.CreateDirectory(Path.Combine(root, "Projects", "cur"));
        Directory.CreateDirectory(Path.Combine(root, "Projects", "new"));
        File.WriteAllBytes(Path.Combine(root, "Projects", "cur", "1.eml"), Msg("maildir"));
        Directory.CreateDirectory(Path.Combine(root, "Saved"));
        File.WriteAllBytes(Path.Combine(root, "Saved", "a.eml"), Msg("eml"));

        var folders = LocalStore.FindFolders(root);
        Assert.Equal(["INBOX", "Junk", "Sent", "INBOX/Receipts", "Projects", "Saved"], folders.Select(f => f.Path));
        Assert.Equal(FolderRole.Inbox, folders[0].Role);
        Assert.Equal("Inbox", folders[0].Name);
        Assert.Equal(FolderRole.Junk, folders[1].Role);
        Assert.Equal(FolderRole.Sent, folders[2].Role);
        Assert.Equal(LocalFolderKind.Maildir, folders.Single(f => f.Path == "Projects").Kind);
        Assert.Equal(LocalFolderKind.Eml, folders.Single(f => f.Path == "Saved").Kind);
        Assert.Single(LocalStore.Read(folders.Single(f => f.Path == "Projects")));
    }

    [Fact]
    public async Task Import_is_incremental_tracks_flags_and_keeps_deleted_mail()
    {
        var root = Path.Combine(_dir, "mail");
        Directory.CreateDirectory(root);
        var inbox = Path.Combine(root, "INBOX");
        var m1 = Msg("One");
        var m2 = Msg("Two");
        var m3 = Msg("Three");
        File.WriteAllBytes(inbox, ThunderbirdMbox((m1, 0), (m2, 0)));
        File.WriteAllBytes(inbox + ".msf", []);

        var account = new Account { Name = "Local", Email = "me@example.com", Provider = ProviderKind.LocalFolder, Local = new LocalSourceOptions { Path = root } };
        _archive.SaveAccount(account);
        Assert.Equal(root, _archive.GetAccounts().Single().Local!.Path);

        var run1 = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, run1.Status);
        Assert.Equal(2, run1.NewMessages);
        var stored = _archive.Query(new MessageQuery { AccountId = account.Id });
        Assert.Equal(2, stored.Count);
        Assert.Contains(stored, s => _archive.GetRawMessage(s.Id).SequenceEqual(m1));

        // Nothing changed: nothing is read again.
        var run2 = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(0, run2.NewMessages);

        // Thunderbird marks One read, deletes Two (and compacts), and receives Three.
        File.WriteAllBytes(inbox, ThunderbirdMbox((m1, 0x0001), (m3, 0)));
        File.SetLastWriteTimeUtc(inbox, DateTime.UtcNow.AddSeconds(5));
        var run3 = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, run3.Status);
        Assert.Equal(1, run3.NewMessages);
        Assert.Equal(1, run3.DeletedOnServer);

        var all = _archive.Query(new MessageQuery { AccountId = account.Id });
        Assert.Equal(3, all.Count); // Two is kept, marked deleted
        Assert.True(all.Single(s => s.Subject == "Two").DeletedOnServer);
        Assert.Equal(MailFlags.Seen, all.Single(s => s.Subject == "One").Flags);
    }

    [Fact]
    public async Task Missing_folder_fails_without_retrying()
    {
        var account = new Account
        {
            Name = "Gone", Email = "x@example.com", Provider = ProviderKind.LocalFolder,
            Local = new LocalSourceOptions { Path = Path.Combine(_dir, "nope") },
        };
        _archive.SaveAccount(account);
        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("does not exist", run.Log);
    }

    [Fact]
    public void Reads_thunderbird_profiles_and_accounts()
    {
        var root = Path.Combine(_dir, "Thunderbird");
        var profile = Path.Combine(root, "Profiles", "abcd1234.default-release");
        var mail = Path.Combine(profile, "ImapMail", "outlook.office365.com");
        Directory.CreateDirectory(mail);
        Directory.CreateDirectory(Path.Combine(profile, "Mail", "Local Folders"));
        File.WriteAllText(Path.Combine(root, "profiles.ini"), """
            [Install6F193CCC56814779]
            Default=Profiles/abcd1234.default-release
            Locked=1

            [Profile0]
            Name=default-release
            IsRelative=1
            Path=Profiles/abcd1234.default-release
            """);
        File.WriteAllText(Path.Combine(profile, "prefs.js"), """
            // Mozilla User Preferences
            user_pref("mail.accountmanager.accounts", "account1,account2,account3");
            user_pref("mail.account.account1.identities", "id1");
            user_pref("mail.account.account1.server", "server1");
            user_pref("mail.account.account2.server", "server2");
            user_pref("mail.account.account3.server", "server3");
            user_pref("mail.identity.id1.useremail", "me@outlook.com");
            user_pref("mail.server.server1.directory-rel", "[ProfD]ImapMail/outlook.office365.com");
            user_pref("mail.server.server1.hostname", "outlook.office365.com");
            user_pref("mail.server.server1.name", "me@outlook.com");
            user_pref("mail.server.server1.type", "imap");
            user_pref("mail.server.server1.userName", "me@outlook.com");
            user_pref("mail.server.server2.directory-rel", "[ProfD]Mail/Local Folders");
            user_pref("mail.server.server2.hostname", "Local Folders");
            user_pref("mail.server.server2.name", "Local Folders");
            user_pref("mail.server.server2.type", "none");
            user_pref("mail.server.server3.type", "rss");
            """);

        var profiles = ThunderbirdProfiles.Find([root]);
        Assert.Single(profiles);
        Assert.True(profiles[0].IsDefault);
        Assert.Equal(Path.GetFullPath(profile), profiles[0].Path);

        var accounts = ThunderbirdProfiles.ReadAccounts(profile);
        Assert.Equal(2, accounts.Count); // the feed account is not mail
        var outlook = accounts[0];
        Assert.Equal("server1", outlook.ServerKey);
        Assert.Equal("me@outlook.com", outlook.Email);
        Assert.True(outlook.IsImap);
        Assert.Equal(mail, outlook.MailPath);
        Assert.True(accounts[1].IsLocalFolders);
    }

    [Fact]
    public void Sync_settings_are_written_once_and_removed_cleanly()
    {
        var profile = Path.Combine(_dir, "profile");
        Directory.CreateDirectory(profile);
        var userJs = Path.Combine(profile, "user.js");
        const string mine = "user_pref(\"browser.startup.homepage\", \"about:blank\");\n";
        File.WriteAllText(userJs, mine);

        Assert.True(ThunderbirdControl.ApplySettings(profile, "server1"));
        Assert.False(ThunderbirdControl.ApplySettings(profile, "server1")); // already there
        Assert.True(ThunderbirdControl.ApplySettings(profile, "server4"));
        var prefs = ThunderbirdProfiles.ReadPrefs(userJs);
        Assert.Equal("true", prefs["mail.server.server1.offline_download"]);
        Assert.Equal("-1", prefs["mail.server.server4.autosync_max_age_days"]);
        Assert.Equal("about:blank", prefs["browser.startup.homepage"]);

        Assert.True(ThunderbirdControl.RemoveSettings(profile, "server1"));
        Assert.True(ThunderbirdControl.RemoveSettings(profile, "server4"));
        Assert.Equal(mine, File.ReadAllText(userJs));
        Assert.False(ThunderbirdControl.IsRunning(profile));
    }

    [Fact]
    public async Task Waiting_for_thunderbird_returns_once_files_stop_changing()
    {
        var dir = Path.Combine(_dir, "busy");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "INBOX");
        using var cts = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 5; i++)
            {
                await File.AppendAllTextAsync(file, "From - x\r\n\r\n");
                await Task.Delay(100);
            }
        });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // A generous upper limit: on a busy test machine the writer itself can be held up for seconds.
        var settled = await ThunderbirdControl.WaitForQuietAsync(dir, TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(60), null, cts.Token);
        await writer;
        Assert.True(settled);
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(600));

        Assert.False(await ThunderbirdControl.WaitForQuietAsync(dir, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(300), null, cts.Token));
    }
}
