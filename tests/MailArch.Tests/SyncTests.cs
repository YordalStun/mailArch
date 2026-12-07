using MailArch.Core;
using MailArch.Core.Storage;
using MailArch.Sync;
using MailKit;
using MailKit.Search;
using Xunit;

namespace MailArch.Tests;

[Collection("dovecot")]
public sealed class SyncTests : IDisposable
{
    private readonly DovecotServer _server;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailarch-sync-" + Guid.NewGuid().ToString("N"));
    private readonly MailArchive _archive;
    private readonly PlainSecretProtector _protector = new();
    private readonly BackupEngine _engine;

    public SyncTests(DovecotServer server)
    {
        _server = server;
        _archive = MailArchive.Open(_dir);
        var creds = new CredentialService(_protector, new OAuthClient(new HttpClient()), _archive);
        _engine = new BackupEngine(_archive, creds, () => new AppSettings { ParallelAccounts = 2 })
        {
            RetryDelays = [TimeSpan.FromMilliseconds(50)],
        };
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private Account AddAccount(string user, ProviderKind kind = ProviderKind.Imap, string password = DovecotServer.Password, int? port = null)
    {
        var a = new Account
        {
            Name = user, Email = user + "@example.com", Provider = kind, Auth = AuthKind.Password, Host = "127.0.0.1",
            Port = port ?? (kind == ProviderKind.Pop3 ? _server.Pop3Port : _server.ImapPort),
            Security = Security.None, UserName = user, ProtectedSecret = _protector.Protect(password),
        };
        _archive.SaveAccount(a);
        return a;
    }

    private static async Task<byte[]> ServerBytes(IMailFolder f, UniqueId uid)
    {
        using var s = await f.GetStreamAsync(uid, string.Empty);
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms);
        return ms.ToArray();
    }

    [SkippableFact]
    public async Task Imap_backs_up_every_folder_exactly_and_then_incrementally()
    {
        Skip.IfNot(_server.Available, "Dovecot is not installed");
        var user = _server.NewUser();
        await _server.AppendAsync(user, "INBOX",
            (TestMail.Simple("marta@example.com", "Photos", "From the lake"), MessageFlags.Seen),
            (TestMail.WithAttachment("Booking", TestMail.Noise(60_000, 11), "ticket.pdf"), MessageFlags.None),
            (TestMail.Simple("bills@power.example", "Statement", "Amount due"), MessageFlags.Flagged));
        await _server.AppendAsync(user, "Sent", (TestMail.Simple(user + "@example.com", "Re: Garage key", "Friday"), MessageFlags.Seen));
        await _server.AppendAsync(user, "Junk", (TestMail.Simple("deals@spam.example", "70% off", "Buy"), MessageFlags.None));
        await _server.AppendAsync(user, "Drafts", (TestMail.Simple(user + "@example.com", "Speech", "Unfinished"), MessageFlags.Draft));
        await _server.AppendAsync(user, "Receipts/2026", (TestMail.Simple("shop@example.com", "Order 1042", "Thanks"), MessageFlags.Seen));
        var account = AddAccount(user);

        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(7, run.NewMessages);

        var folders = _archive.GetFolders(account.Id).ToDictionary(f => f.Path);
        Assert.Equal(FolderRole.Inbox, folders["INBOX"].Role);
        Assert.Equal(FolderRole.Sent, folders["Sent"].Role);
        Assert.Equal(FolderRole.Junk, folders["Junk"].Role);
        Assert.Equal(FolderRole.Drafts, folders["Drafts"].Role);
        Assert.Equal(1, folders["Receipts/2026"].MessageCount);
        Assert.Equal(3, folders["INBOX"].MessageCount);

        // Every archived message is byte-for-byte what the server holds.
        using (var c = await _server.ConnectAsync(user))
        {
            await c.Inbox.OpenAsync(FolderAccess.ReadOnly);
            foreach (var uid in await c.Inbox.SearchAsync(SearchQuery.All))
            {
                var serverRaw = await ServerBytes(c.Inbox, uid);
                var match = _archive.Query(new MessageQuery { FolderId = folders["INBOX"].Id })
                    .Select(m => _archive.GetRawMessage(m.Id)).Count(r => r.AsSpan().SequenceEqual(serverRaw));
                Assert.Equal(1, match);
            }
        }
        var flagged = _archive.Query(new MessageQuery { FolderId = folders["INBOX"].Id, Search = "Statement" }).Single();
        Assert.True(flagged.Flags.HasFlag(MailFlags.Flagged));

        // Nothing changed: the second run downloads nothing.
        var again = await _engine.RunAsync(RunTrigger.Scheduled);
        Assert.Equal(0, again.NewMessages);
        Assert.Equal(0, again.BytesDownloaded);

        // Server changes: one new, one deleted, one flag changed.
        await _server.AppendAsync(user, "INBOX", (TestMail.Simple("jonas@example.com", "New one", "Hello"), MessageFlags.None));
        using (var c = await _server.ConnectAsync(user))
        {
            await c.Inbox.OpenAsync(FolderAccess.ReadWrite);
            var photos = (await c.Inbox.SearchAsync(SearchQuery.SubjectContains("Photos"))).Single();
            var statement = (await c.Inbox.SearchAsync(SearchQuery.SubjectContains("Statement"))).Single();
            await c.Inbox.AddFlagsAsync(statement, MessageFlags.Seen, true);
            await c.Inbox.AddFlagsAsync(photos, MessageFlags.Deleted, true);
            await c.Inbox.ExpungeAsync();
            await c.DisconnectAsync(true);
        }

        var third = await _engine.RunAsync(RunTrigger.Scheduled);
        Assert.Equal(1, third.NewMessages);
        Assert.Equal(1, third.DeletedOnServer);
        var photosMsg = _archive.Query(new MessageQuery { Search = "Photos" }).Single();
        Assert.True(photosMsg.DeletedOnServer);
        Assert.NotEmpty(_archive.GetRawMessage(photosMsg.Id)); // kept forever
        var st = _archive.Query(new MessageQuery { FolderId = folders["INBOX"].Id, Search = "Statement" }).Single();
        Assert.True(st.Flags.HasFlag(MailFlags.Seen));

        Assert.Equal(3, _archive.GetRuns().Count);
    }

    [SkippableFact]
    public async Task Copy_in_another_folder_is_linked_not_downloaded()
    {
        Skip.IfNot(_server.Available, "Dovecot is not installed");
        var user = _server.NewUser();
        var big = TestMail.WithAttachment("Big report", TestMail.Noise(300_000, 12), "report.pdf");
        await _server.AppendAsync(user, "INBOX", (big, MessageFlags.Seen));
        AddAccount(user);
        await _engine.RunAsync(RunTrigger.Manual);

        using (var c = await _server.ConnectAsync(user))
        {
            await c.Inbox.OpenAsync(FolderAccess.ReadWrite);
            var archiveFolder = await DovecotServer.GetOrCreateAsync(c, "Archive");
            await c.Inbox.CopyToAsync((await c.Inbox.SearchAsync(SearchQuery.All)).ToList(), archiveFolder);
            await c.DisconnectAsync(true);
        }
        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(0, run.NewMessages);
        Assert.True(run.BytesDownloaded < 1000, $"downloaded {run.BytesDownloaded} bytes");
        var msg = _archive.Query(new MessageQuery()).Single();
        Assert.Equal(2, _archive.GetLocations(msg.Id).Count);
    }

    [SkippableFact]
    public async Task Pop3_backs_up_inbox_by_uidl()
    {
        Skip.IfNot(_server.Available, "Dovecot is not installed");
        var user = _server.NewUser();
        await _server.AppendAsync(user, "INBOX",
            (TestMail.Simple("a@example.com", "One", "1"), MessageFlags.None),
            (TestMail.Simple("b@example.com", "Two", "2"), MessageFlags.None));
        AddAccount(user, ProviderKind.Pop3);

        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(2, run.NewMessages);
        Assert.Equal(0, (await _engine.RunAsync(RunTrigger.Manual)).NewMessages);

        using (var c = await _server.ConnectAsync(user))
        {
            await c.Inbox.OpenAsync(FolderAccess.ReadWrite);
            await c.Inbox.AddFlagsAsync((await c.Inbox.SearchAsync(SearchQuery.SubjectContains("One"))).Single(), MessageFlags.Deleted, true);
            await c.Inbox.ExpungeAsync();
        }
        var after = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(1, after.DeletedOnServer);
        Assert.True(_archive.Query(new MessageQuery { Search = "subject:One" }).Single().DeletedOnServer);
    }

    [SkippableFact]
    public async Task Wrong_password_fails_without_retrying()
    {
        Skip.IfNot(_server.Available, "Dovecot is not installed");
        AddAccount(_server.NewUser(), password: "wrong");
        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("rejected the sign-in", run.Log);
        Assert.DoesNotContain("Retrying", run.Log);
    }

    [Fact]
    public async Task Bridge_not_running_is_retried_then_reported()
    {
        var a = AddAccount("proton", ProviderKind.ProtonBridge, port: 1); // nothing listens on port 1
        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("Proton Mail Bridge is not running.", run.Log);
        Assert.Contains("Retrying", run.Log);
        Assert.Equal(a.Id, _engine.Current!.Accounts.Single().AccountId);
    }
}

public sealed class ScheduleTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 14, 0, 0);

    [Fact]
    public void Every_hours_waits_from_last_run()
    {
        var s = new AppSettings { Schedule = ScheduleKind.EveryHours, EveryHours = 6 };
        Assert.Equal(Now, s.NextRun(null, Now));
        Assert.Equal(new DateTime(2026, 12, 7, 18, 0, 0), s.NextRun(new DateTime(2026, 12, 7, 12, 0, 0), Now));
        Assert.Equal(Now, s.NextRun(new DateTime(2026, 12, 6, 12, 0, 0), Now)); // overdue: run now
    }

    [Fact]
    public void Daily_runs_at_time_and_catches_up_missed_slot()
    {
        var s = new AppSettings { Schedule = ScheduleKind.DailyAt, DailyAt = "02:30" };
        Assert.Equal(new DateTime(2026, 12, 8, 2, 30, 0), s.NextRun(new DateTime(2026, 12, 7, 2, 30, 5), Now));
        Assert.Equal(Now, s.NextRun(new DateTime(2026, 12, 6, 2, 30, 0), Now)); // PC was off at 02:30 today
        var evening = new AppSettings { Schedule = ScheduleKind.DailyAt, DailyAt = "22:00" };
        Assert.Equal(new DateTime(2026, 12, 7, 22, 0, 0), evening.NextRun(new DateTime(2026, 12, 6, 22, 0, 0), Now));
    }

    [Fact]
    public void Manual_never_runs_by_itself()
    {
        Assert.Null(new AppSettings { Schedule = ScheduleKind.Manual }.NextRun(null, Now));
    }
}
