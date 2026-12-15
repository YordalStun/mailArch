using System.Net;
using System.Text;
using System.Text.Json;
using MailArch.Core;
using MailArch.Core.Storage;
using MailArch.Sync;
using MailArch.Sync.Receiver;

namespace MailArch.Tests;

/// <summary>Cloudflare forward receiver: telling forwards apart, and collecting from the Worker.</summary>
public sealed class ReceiverTests : IDisposable
{
    private const string Token = "test-token-0123456789";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailarch-recv-" + Guid.NewGuid().ToString("N"));
    private readonly MailArchive _archive;
    private readonly PlainSecretProtector _protector = new();
    private readonly FakeReceiver _cloud = new();
    private readonly BackupEngine _engine;

    public ReceiverTests()
    {
        _archive = MailArchive.Open(_dir);
        var creds = new CredentialService(_protector, new OAuthClient(new HttpClient()), _archive);
        _engine = new BackupEngine(_archive, creds, () => new AppSettings()) { RetryDelays = [], ReceiverHttp = new HttpClient(_cloud) };
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ───────────────────────── sample mail ─────────────────────────

    private static string Original(string subject = "Invoice 42") =>
        "From: Shop <orders@shop.example>\r\nTo: me@outlook.com\r\nSubject: " + subject + "\r\n" +
        "Message-ID: <" + Guid.NewGuid().ToString("N") + "@shop.example>\r\nDate: Mon, 14 Dec 2026 09:00:00 +0000\r\n" +
        "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"inner\"\r\n\r\n" +
        "--inner\r\nContent-Type: text/plain\r\n\r\nYour invoice is attached.\r\n" +
        "--inner\r\nContent-Type: application/pdf; name=\"invoice.pdf\"\r\nContent-Disposition: attachment; filename=\"invoice.pdf\"\r\n" +
        "Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQKJcfsj6IK\r\n--inner--\r\n";

    private static string Wrapper(string from, string subject, string[] emails, bool ruleHeader = false, string? extraPart = null, bool base64 = false)
    {
        var sb = new StringBuilder();
        sb.Append($"From: Me <{from}>\r\nTo: outlook@my.example\r\nSubject: {subject}\r\n");
        if (ruleHeader) sb.Append($"{ForwardClassifier.ExchangeRuleHeader}: {from}\r\n");
        sb.Append("MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"wrap\"\r\n\r\n");
        sb.Append("--wrap\r\nContent-Type: text/plain; charset=us-ascii\r\n\r\n\r\n");
        foreach (var e in emails)
        {
            if (base64)
                sb.Append("--wrap\r\nContent-Type: application/octet-stream; name=\"original.eml\"\r\nContent-Disposition: attachment; filename=\"original.eml\"\r\n" +
                          "Content-Transfer-Encoding: base64\r\n\r\n" + Convert.ToBase64String(Encoding.ASCII.GetBytes(e), Base64FormattingOptions.InsertLineBreaks) + "\r\n");
            else
                sb.Append("--wrap\r\nContent-Type: message/rfc822\r\nContent-Disposition: attachment\r\n\r\n" + e + "\r\n");
        }
        if (extraPart != null) sb.Append(extraPart);
        sb.Append("--wrap--\r\n");
        return sb.ToString();
    }

    private static byte[] B(string s) => Encoding.ASCII.GetBytes(s);
    private static ReceiverOptions Owner(params string[] a) => new() { ForwardedFrom = a.ToList() };

    // ───────────────────────── classification ─────────────────────────

    [Fact]
    public void Normal_auto_forward_is_kept_exactly_as_received()
    {
        // Gmail and Outlook auto-forwarding deliver the original message with delivery headers on top.
        var raw = B("Received: from mail-sor-f41.google.com\r\nX-Forwarded-To: gmail@my.example\r\nX-Forwarded-For: me@gmail.com gmail@my.example\r\n" + Original());
        var c = ForwardClassifier.Classify(raw, Owner("me@gmail.com"));
        Assert.Equal(ForwardKind.Original, c.Kind);
        Assert.Equal(raw, Assert.Single(c.Messages));
    }

    [Fact]
    public void Outlook_forward_as_attachment_rule_is_unwrapped_to_the_exact_original()
    {
        var inner = Original();
        // Recognised by Outlook's inbox-rule stamp even before you list your address...
        var c = ForwardClassifier.Classify(B(Wrapper("me@outlook.com", "FW: Invoice 42", [inner], ruleHeader: true)), new ReceiverOptions());
        Assert.Equal(ForwardKind.Unwrapped, c.Kind);
        Assert.Equal(inner, Encoding.ASCII.GetString(Assert.Single(c.Messages)));
        Assert.Equal("me@outlook.com", c.ForwardedBy);

        // ...and by your listed address without it (Gmail "Forward as attachment" by hand).
        c = ForwardClassifier.Classify(B(Wrapper("Me@Outlook.com", "Fwd: Invoice 42", [inner])), Owner("me@outlook.com"));
        Assert.Equal(ForwardKind.Unwrapped, c.Kind);
        Assert.Equal(inner, Encoding.ASCII.GetString(c.Messages[0]));
    }

    [Fact]
    public void An_email_someone_else_sent_with_an_email_attached_is_kept_whole()
    {
        // A colleague forwarded you something as an attachment, and your auto-forward passed it on.
        var raw = B(Wrapper("colleague@work.example", "FW: look at this", [Original()]));
        var c = ForwardClassifier.Classify(raw, Owner("me@outlook.com"));
        Assert.Equal(ForwardKind.Original, c.Kind);
        Assert.Equal(raw, c.Messages[0]);

        // Unless you ask for every attached email to be unwrapped.
        c = ForwardClassifier.Classify(raw, new ReceiverOptions { Unwrap = UnwrapMode.Always });
        Assert.Equal(ForwardKind.Unwrapped, c.Kind);

        // Or for nothing to be unwrapped.
        c = ForwardClassifier.Classify(B(Wrapper("me@outlook.com", "FW: x", [Original()], ruleHeader: true)), new ReceiverOptions { Unwrap = UnwrapMode.Never });
        Assert.Equal(ForwardKind.Original, c.Kind);
    }

    [Fact]
    public void Several_attached_emails_and_eml_files_each_become_a_message()
    {
        var a = Original("One");
        var b = Original("Two");
        var c = ForwardClassifier.Classify(B(Wrapper("me@outlook.com", "FW: two", [a, b])), Owner("me@outlook.com"));
        Assert.Equal(ForwardKind.Unwrapped, c.Kind);
        Assert.Equal([a, b], c.Messages.Select(m => Encoding.ASCII.GetString(m)));

        var e = ForwardClassifier.Classify(B(Wrapper("me@outlook.com", "FW: file", [a], base64: true)), Owner("me@outlook.com"));
        Assert.Equal(ForwardKind.Unwrapped, e.Kind);
        Assert.Equal(a, Encoding.ASCII.GetString(e.Messages[0]));
    }

    [Fact]
    public void A_message_you_wrote_with_files_and_an_email_attached_is_kept_whole()
    {
        var pdf = "--wrap\r\nContent-Type: application/pdf; name=\"notes.pdf\"\r\nContent-Disposition: attachment; filename=\"notes.pdf\"\r\n" +
                  "Content-Transfer-Encoding: base64\r\n\r\nJVBERi0xLjQK\r\n";
        var c = ForwardClassifier.Classify(B(Wrapper("me@outlook.com", "Notes and the invoice", [Original()], extraPart: pdf)), Owner("me@outlook.com"));
        Assert.Equal(ForwardKind.Original, c.Kind);
    }

    [Fact]
    public void Inline_forward_from_you_is_kept_and_flagged()
    {
        var raw = B("From: Me <me@outlook.com>\r\nTo: outlook@my.example\r\nSubject: FW: Invoice 42\r\n\r\n-----Original Message-----\r\nFrom: Shop\r\n\r\nYour invoice.\r\n");
        var c = ForwardClassifier.Classify(raw, Owner("me@outlook.com"));
        Assert.Equal(ForwardKind.InlineForward, c.Kind);
        Assert.Equal(raw, c.Messages[0]);
    }

    [Fact]
    public void Broken_mail_is_kept_as_received()
    {
        var raw = B("this is not an email at all");
        var c = ForwardClassifier.Classify(raw, new ReceiverOptions());
        Assert.Equal(raw, Assert.Single(c.Messages));
    }

    // ───────────────────────── collecting ─────────────────────────

    private Account Add(string address, ReceiverOptions? o = null, string token = Token)
    {
        var a = new Account
        {
            Name = address, Email = address, Provider = ProviderKind.ForwardReceiver, Auth = AuthKind.Password,
            Host = "https://mailarch-receiver.test.workers.dev", ProtectedSecret = _protector.Protect(token), Receiver = o ?? new ReceiverOptions(),
        };
        _archive.SaveAccount(a);
        return a;
    }

    [Fact]
    public async Task Each_address_is_collected_into_its_own_account_then_removed_from_cloudflare()
    {
        var gmail = Add("gmail@my.example");
        var outlook = Add("outlook@my.example", Owner("me@outlook.com"));
        Assert.Equal("me@outlook.com", _archive.GetAccounts().Single(a => a.Id == outlook.Id).Receiver!.ForwardedFrom.Single());

        var inner = Original("From Outlook");
        _cloud.Add("gmail@my.example", B(Original("First")));
        _cloud.Add("gmail@my.example", B(Original("Second")));
        _cloud.Add("outlook@my.example", B(Wrapper("me@outlook.com", "FW: From Outlook", [inner], ruleHeader: true)));
        _cloud.Add("stranger@my.example", B(Original("Nobody's")));

        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(3, run.NewMessages);
        Assert.Contains("unwrapped", run.Log);

        Assert.Equal(["First", "Second"], _archive.Query(new MessageQuery { AccountId = gmail.Id }).Select(m => m.Subject).Order());
        var fromOutlook = Assert.Single(_archive.Query(new MessageQuery { AccountId = outlook.Id }));
        Assert.Equal("From Outlook", fromOutlook.Subject);
        Assert.Equal(inner, Encoding.ASCII.GetString(_archive.GetRawMessage(fromOutlook.Id)));

        // Collected mail is gone from Cloudflare; mail for an address with no account waits there.
        Assert.Equal(["stranger@my.example"], _cloud.Items.Values.Select(i => i.To).ToList());

        var again = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(0, again.NewMessages);
    }

    [Fact]
    public async Task Nothing_is_lost_when_cloudflare_cannot_delete()
    {
        var a = Add("gmail@my.example");
        _cloud.Add("gmail@my.example", B(Original("Keep me")));
        _cloud.FailDeletes = true;
        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Failed, run.Status);       // the delete failed...
        Assert.Single(_archive.Query(new MessageQuery { AccountId = a.Id })); // ...after the message was archived
        Assert.Single(_cloud.Items);

        _cloud.FailDeletes = false;
        var again = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, again.Status);
        Assert.Equal(0, again.NewMessages);              // recognised, not stored twice
        Assert.Empty(_cloud.Items);
    }

    [Fact]
    public async Task Keep_on_receiver_leaves_mail_there_without_storing_it_twice()
    {
        var a = Add("gmail@my.example", new ReceiverOptions { KeepOnReceiver = true });
        _cloud.Add("gmail@my.example", B(Original("Stay")));
        Assert.Equal(1, (await _engine.RunAsync(RunTrigger.Manual)).NewMessages);
        Assert.Equal(0, (await _engine.RunAsync(RunTrigger.Manual)).NewMessages);
        Assert.Single(_cloud.Items);
        Assert.Single(_archive.Query(new MessageQuery { AccountId = a.Id }));
    }

    [Fact]
    public async Task A_message_kv_still_lists_after_deleting_it_is_skipped()
    {
        // Workers KV can list a key for up to a minute after it was deleted.
        var a = Add("gmail@my.example");
        _cloud.Add("gmail@my.example", B(Original("Real")));
        _cloud.Ghosts.Add("mail/gmail%40my.example/2026-01-01T00:00:00.0000000+00:00-gone.eml");
        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal("Real", Assert.Single(_archive.Query(new MessageQuery { AccountId = a.Id })).Subject);
    }

    [Fact]
    public async Task Many_messages_are_removed_in_batches_the_worker_accepts()
    {
        var a = Add("gmail@my.example");
        for (var i = 0; i < 250; i++) _cloud.Add("gmail@my.example", B(Original("M" + i)));
        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(250, run.NewMessages);
        Assert.Empty(_cloud.Items);
    }

    // ───────────────────────── several mailboxes, one address ─────────────────────────

    /// <summary>What Gmail's automatic forwarding delivers: the original with Gmail's delivery headers on top.</summary>
    private static string GmailForward(string original, string mailbox = "me@gmail.com") =>
        $"Delivered-To: {mailbox}\r\nX-Forwarded-To: archive@my.example\r\nX-Forwarded-For: {mailbox} archive@my.example\r\n" + original;

    [Fact]
    public void Each_message_is_handled_by_the_mailbox_it_came_through()
    {
        var o = new ReceiverOptions
        {
            Sources =
            [
                new ForwardSource { Address = "me@outlook.com", Name = "Outlook", Style = ForwardStyle.AsAttachment },
                new ForwardSource { Address = "me@gmail.com", Name = "Gmail", Style = ForwardStyle.AsIs },
            ],
        };
        var inner = Original();

        // Outlook wraps: unwrapped, even with a stray extra file (the wrapper is kept too then).
        var c = ForwardClassifier.Classify(B(Wrapper("me@outlook.com", "FW: x", [inner], ruleHeader: true)), o, "SRS0=ab=CD=outlook.com=me@outlook.com", "archive@my.example");
        Assert.Equal(ForwardKind.Unwrapped, c.Kind);
        Assert.Equal("Outlook", c.Source!.Name);
        var pdf = "--wrap\r\nContent-Type: application/pdf\r\nContent-Disposition: attachment; filename=\"a.pdf\"\r\n\r\nx\r\n";
        c = ForwardClassifier.Classify(B(Wrapper("me@outlook.com", "FW: x", [inner], ruleHeader: true, extraPart: pdf)), o, null, "archive@my.example");
        Assert.Equal(ForwardKind.Unwrapped, c.Kind);
        Assert.Equal(2, c.Messages.Count);
        Assert.Equal(inner, Encoding.ASCII.GetString(c.Messages[1]));

        // Gmail passes on the original; one that has an email attached (from a colleague) stays whole.
        var colleague = Wrapper("colleague@work.example", "have a look", [inner]);
        var raw = B(GmailForward(colleague));
        c = ForwardClassifier.Classify(raw, o, "me+caf_=archive=my.example@gmail.com", "archive@my.example");
        Assert.Equal(ForwardKind.Original, c.Kind);
        Assert.Equal("Gmail", c.Source!.Name);
        Assert.Equal(raw, Assert.Single(c.Messages));

        // Even on "work it out", someone else's attached email is never unwrapped.
        o.Sources[1].Style = ForwardStyle.Auto;
        c = ForwardClassifier.Classify(raw, o, null, "archive@my.example");
        Assert.Equal(ForwardKind.Original, c.Kind);
        Assert.Equal("Gmail", c.Source!.Name);
    }

    [Fact]
    public void The_forwarding_mailbox_is_read_from_the_headers_providers_add()
    {
        var none = new ReceiverOptions();
        Assert.Equal("me@gmail.com", ForwardClassifier.Classify(B(GmailForward(Original())), none, null, "archive@my.example").Mailbox);
        Assert.Equal("me@gmail.com", ForwardClassifier.Classify(B(Original()), none, "me+caf_=archive=my.example@gmail.com", "archive@my.example").Mailbox);
        Assert.Equal("me@outlook.com", ForwardClassifier.Classify(B(Wrapper("me@outlook.com", "FW: x", [Original()], ruleHeader: true)), none, null, "archive@my.example").Mailbox);
        Assert.Equal("me@icloud.com", ForwardClassifier.Classify(B("Resent-From: me@icloud.com\r\n" + Original()), none, null, "archive@my.example").Mailbox);
        // The receiving address and others at the same domain are never taken for a mailbox.
        Assert.Null(ForwardClassifier.Classify(B("Delivered-To: archive@my.example\r\n" + Original()), none, "SRS0=x=y=shop.example=orders@shop.example", "archive@my.example").Mailbox);
    }

    [Fact]
    public async Task One_address_collects_several_mailboxes_into_folders_of_their_own()
    {
        var a = Add("archive@my.example", new ReceiverOptions
        {
            Sources = [new ForwardSource { Address = "me@outlook.com", Name = "Outlook" }],
        });
        var inner = Original("Via Outlook");
        _cloud.Add("archive@my.example", B(Wrapper("me@outlook.com", "FW: Via Outlook", [inner], ruleHeader: true)));
        _cloud.Add("archive@my.example", B(GmailForward(Original("Via Gmail"))), "me+caf_=archive=my.example@gmail.com");
        _cloud.Add("archive@my.example", B(Original("Sent straight here")));

        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(3, run.NewMessages);
        Assert.Contains("me@gmail.com", run.Log); // told about the new mailbox

        var folders = _archive.GetFolders(a.Id).ToDictionary(f => f.Name);
        Assert.Equal(["Inbox", "Outlook", "me@gmail.com"], folders.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("Via Outlook", Assert.Single(_archive.Query(new MessageQuery { FolderId = folders["Outlook"].Id })).Subject);
        Assert.Equal("Via Gmail", Assert.Single(_archive.Query(new MessageQuery { FolderId = folders["me@gmail.com"].Id })).Subject);
        Assert.Equal("Sent straight here", Assert.Single(_archive.Query(new MessageQuery { FolderId = folders["Inbox"].Id })).Subject);

        // Gmail was added to the account's list by itself, ready to be named or set.
        var saved = _archive.GetAccounts().Single(x => x.Id == a.Id).Receiver!;
        Assert.Equal(["me@outlook.com", "me@gmail.com"], saved.Sources.Select(x => x.Address));
        Assert.Empty(_cloud.Items);
        Assert.Equal(0, (await _engine.RunAsync(RunTrigger.Manual)).NewMessages);
    }

    [Fact]
    public void Older_settings_still_read_as_mailboxes()
    {
        var o = JsonSerializer.Deserialize<ReceiverOptions>("""{"ForwardedFrom":["Me@Outlook.com"],"Unwrap":1}""")!;
        var s = Assert.Single(o.AllSources());
        Assert.Equal("me@outlook.com", s.Address);
        Assert.Equal(ForwardStyle.AsIs, s.Style);
        Assert.True(o.FolderPerSource);
    }

    [Fact]
    public async Task A_wrong_token_fails_without_retrying()
    {
        Add("gmail@my.example", token: "wrong-token-xxxxxxxx");
        var run = await _engine.RunAsync(RunTrigger.Manual);
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Contains("refused the token", run.Log);
    }

    [Fact]
    public void Receiver_addresses_are_normalised()
    {
        Assert.Equal("https://x.workers.dev/", ReceiverClient.Normalize("x.workers.dev").ToString());
        Assert.Equal("https://x.workers.dev/", ReceiverClient.Normalize(" https://x.workers.dev/ ").ToString());
        Assert.Throws<ArgumentException>(() => ReceiverClient.Normalize("http://x.workers.dev"));
    }

    /// <summary>Behaves like receiver/cloudflare/worker.js's API.</summary>
    private sealed class FakeReceiver : HttpMessageHandler
    {
        public sealed record Item(string To, byte[] Raw, DateTimeOffset Received, string From = "x@y");
        public SortedDictionary<string, Item> Items { get; } = new(StringComparer.Ordinal);
        public bool FailDeletes { get; set; }
        /// <summary>Keys that are listed but already gone, as KV shows them just after a delete.</summary>
        public List<string> Ghosts { get; } = [];
        private int _n;

        public void Add(string to, byte[] raw, string envelopeFrom = "x@y")
        {
            var received = DateTimeOffset.UtcNow.AddSeconds(_n);
            Items[$"mail/{Uri.EscapeDataString(to)}/{received:O}-{_n++:D4}.eml"] = new Item(to, raw, received, envelopeFrom);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Headers.Authorization?.Parameter != Token) return Json(new { error = "Wrong or missing token" }, HttpStatusCode.Unauthorized);
            var q = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query);
            switch (req.Method.Method + " " + req.RequestUri.AbsolutePath)
            {
                case "GET /api/info":
                    return Json(new
                    {
                        version = "1",
                        addresses = Items.Values.GroupBy(i => i.To).Select(g => new { address = g.Key, count = g.Count(), bytes = g.Sum(i => i.Raw.Length) }),
                    });
                case "GET /api/list":
                    var prefix = q["address"] is { } a ? $"mail/{Uri.EscapeDataString(a)}/" : "mail/";
                    var limit = int.Parse(q["limit"] ?? "500");
                    var start = int.Parse(q["cursor"] ?? "0");
                    var keys = Items.Keys.Concat(Ghosts).Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
                    var page = keys.Skip(start).Take(limit).ToList();
                    return Json(new
                    {
                        items = page.Select(k => Items.TryGetValue(k, out var i)
                            ? new { key = k, size = i.Raw.Length, to = i.To, from = i.From, subject = "", received = i.Received }
                            : new { key = k, size = 10, to = "gmail@my.example", from = "x@y", subject = "", received = DateTimeOffset.UnixEpoch }),
                        cursor = start + limit < keys.Count ? (start + limit).ToString() : null,
                    });
                case "GET /api/raw":
                    return Items.TryGetValue(q["key"]!, out var it)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(it.Raw) }
                        : Json(new { error = "Not found" }, HttpStatusCode.NotFound);
                case "POST /api/delete":
                    if (FailDeletes) return Json(new { error = "boom" }, HttpStatusCode.InternalServerError);
                    var body = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                    if (body.RootElement.GetProperty("keys").GetArrayLength() > 100)
                        return Json(new { error = "At most 100 keys per call" }, HttpStatusCode.BadRequest);
                    var n = 0;
                    foreach (var k in body.RootElement.GetProperty("keys").EnumerateArray())
                        if (Items.Remove(k.GetString()!)) n++;
                    return Json(new { deleted = n });
                default:
                    return Json(new { error = "Not found" }, HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Json(object o, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
    }
}
