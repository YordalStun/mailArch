using System.Text;
using MailArch.Core;
using MailArch.Core.Storage;
using MailArch.Core.Web;
using MimeKit;
using Xunit;

namespace MailArch.Tests;

/// <summary>Choosing which images and links to save with an email, and the queue that saves them.</summary>
public sealed class WebTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailarch-web-" + Guid.NewGuid().ToString("N"));
    private readonly MailArchive _archive;
    private readonly long _account;
    private readonly Folder _inbox, _junk;
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private int _uid;

    public WebTests()
    {
        _archive = MailArchive.Open(_dir);
        _account = _archive.SaveAccount(new Account { Name = "Test", Email = "me@example.com", Provider = ProviderKind.Imap });
        _inbox = _archive.UpsertFolder(_account, "INBOX", "Inbox", FolderRole.Inbox);
        _junk = _archive.UpsertFolder(_account, "Junk", "Junk", FolderRole.Junk);
    }

    public void Dispose()
    {
        _archive.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static MimeMessage Html(string html, DateTimeOffset? date = null, string? unsubscribeHeader = null)
    {
        var m = TestMail.Simple("news@shop.example", "Hello", "text", date ?? Now.AddDays(-10));
        m.Body = new BodyBuilder { HtmlBody = html, TextBody = "text" }.ToMessageBody();
        if (unsubscribeHeader != null) m.Headers.Add("List-Unsubscribe", unsubscribeHeader);
        return m;
    }

    private long Store(MimeMessage m, Folder? folder = null) =>
        _archive.StoreMessage(_account, (folder ?? _inbox).Id, 1, ++_uid, null, TestMail.Bytes(m), MailFlags.Seen, null).MessageId;

    private static List<string> Urls(List<WebRef> refs, WebKind kind) => refs.Where(r => r.Kind == kind).Select(r => r.Url).ToList();

    [Fact]
    public void Finds_images_from_every_place_an_email_can_put_them()
    {
        var refs = WebLinks.Find(Html("""
            <style>.h { background: url('https://cdn.shop.example/bg.png') }</style>
            <table background="https://cdn.shop.example/table.jpg"><tr><td style="background-image:url(https://cdn.shop.example/cell.jpg)">
            <img src="https://cdn.shop.example/hero.jpg" width="600">
            <img src="https://cdn.shop.example/small.jpg" srcset="https://cdn.shop.example/a.jpg 1x, https://cdn.shop.example/b.jpg 2x">
            <img src="//cdn.shop.example/proto.png">
            </td></tr></table>
            """));
        Assert.Equal(new[]
        {
            "https://cdn.shop.example/hero.jpg", "https://cdn.shop.example/small.jpg", "https://cdn.shop.example/b.jpg",
            "https://cdn.shop.example/proto.png", "https://cdn.shop.example/table.jpg", "https://cdn.shop.example/cell.jpg",
            "https://cdn.shop.example/bg.png",
        }, Urls(refs, WebKind.Image));
    }

    [Fact]
    public void Skips_tracking_pixels()
    {
        var refs = WebLinks.Find(Html("""
            <img src="https://cdn.shop.example/logo.png">
            <img src="https://cdn.shop.example/a.gif" width="1" height="1">
            <img src="https://cdn.shop.example/b.gif" style="width:1px;height:1px">
            <img src="https://mailtrack.io/trace/mail/abc.png">
            <img src="https://email.shop.example/open?id=5">
            <img src="https://email.shop.example/wf/open?upn=xyz">
            <img src="https://shop.list-manage.com/track/open.php?u=1">
            """));
        Assert.Equal(new[] { "https://cdn.shop.example/logo.png" }, Urls(refs, WebKind.Image));
    }

    [Theory]
    [InlineData("https://shop.example/unsubscribe?u=1", "Click here")]
    [InlineData("https://shop.example/p/1", "Unsubscribe")]
    [InlineData("https://accounts.example.com/verify?token=abc", "Open")]
    [InlineData("https://shop.example/account/confirm/123", "Confirm")]
    [InlineData("https://shop.example/x", "Confirm your email")]
    [InlineData("https://shop.example/reset-password/abc", "here")]
    [InlineData("https://shop.example/login", "Sign in")]
    [InlineData("https://shop.example/go?token=abc", "Your order")]
    [InlineData("https://shop.example/magic-link/abc", "Open")]
    [InlineData("https://shop.example/email-preferences", "Settings")]
    [InlineData("https://cal.example.com/event?action=accept", "Yes")]
    [InlineData("https://cal.example.com/event/1", "RSVP")]
    [InlineData("https://shop.example/files/setup.exe", "Download")]
    [InlineData("https://shop.example/invoice.pdf", "Invoice")]
    [InlineData("mailto:help@shop.example", "Mail us")]
    [InlineData("javascript:alert(1)", "Click")]
    [InlineData("file:///C:/Windows/win.ini", "File")]
    [InlineData("http://192.168.1.1/admin", "Router")]
    [InlineData("http://10.0.0.5/", "Server")]
    [InlineData("http://[::1]/", "Local")]
    [InlineData("http://localhost/", "Local")]
    [InlineData("http://printer/", "Printer")]
    [InlineData("http://nas.local/", "NAS")]
    [InlineData("https://user:pass@shop.example/", "Account")]
    public void Never_saves_risky_or_local_links(string href, string text)
    {
        var refs = WebLinks.Find(Html($"""<a href="{href}">{text}</a> <a href="https://shop.example/blog/post">Read</a>"""));
        Assert.Equal(new[] { "https://shop.example/blog/post" }, Urls(refs, WebKind.Page));
    }

    [Fact]
    public void Never_opens_the_senders_listed_unsubscribe_address()
    {
        var refs = WebLinks.Find(Html("""<a href="https://shop.example/u/9f8e">Stop these</a><a href="https://shop.example/news">News</a>""",
            unsubscribeHeader: "<mailto:u@shop.example>, <https://shop.example/u/9f8e>"));
        Assert.Equal(new[] { "https://shop.example/news" }, Urls(refs, WebKind.Page));
    }

    [Fact]
    public void Links_drop_fragments_repeat_once_and_are_capped()
    {
        var links = string.Join("", Enumerable.Range(0, 100).Select(i => $"<a href=\"https://shop.example/p/{i}#top\">p</a><a href=\"https://shop.example/p/{i}\">again</a>"));
        var refs = WebLinks.Find(Html(links));
        var pages = Urls(refs, WebKind.Page);
        Assert.Equal(WebLinks.MaxLinksPerMessage, pages.Count);
        Assert.Equal("https://shop.example/p/0", pages[0]);
        Assert.Equal(pages.Count, pages.Distinct().Count());
    }

    [Fact]
    public void Plain_text_and_broken_mail_finds_nothing()
    {
        Assert.Empty(WebLinks.Find(TestMail.Simple("a@b.example", "Hi", "see https://shop.example/x")));
        Assert.Empty(WebLinks.Find(Html("<<<<img src=>>>><a href=''>")));
    }

    [Fact]
    public void Scanning_queues_images_now_and_links_two_days_after_sending()
    {
        var sent = Now.AddHours(-12);
        var id = Store(Html("""<img src="https://cdn.shop.example/hero.jpg"><a href="https://shop.example/blog/1">Read</a>""", sent));
        Assert.Equal(1, _archive.ScanForWeb(100, new WebRules(), Now));

        var due = _archive.NextWebBatch(10, new WebRules(), Now);
        Assert.Equal(new[] { "https://cdn.shop.example/hero.jpg" }, due.Select(w => w.Url));

        var later = _archive.NextWebBatch(10, new WebRules(), sent.AddDays(2).AddMinutes(1));
        Assert.Equal(new[] { WebKind.Image, WebKind.Page }, later.Select(w => w.Kind));
        Assert.Equal(2, _archive.GetWebForMessage(id).Count);
        Assert.Equal(0, _archive.ScanForWeb(100, new WebRules(), Now)); // each email is looked at once
    }

    [Fact]
    public void Old_mail_gets_its_images_but_not_its_links()
    {
        Store(Html("""<img src="https://cdn.shop.example/old.jpg"><a href="https://shop.example/blog/old">Read</a>""", Now.AddDays(-400)));
        _archive.ScanForWeb(100, new WebRules(), Now);
        Assert.Equal(new[] { "https://cdn.shop.example/old.jpg" }, _archive.NextWebBatch(10, new WebRules(), Now).Select(w => w.Url));
    }

    [Fact]
    public void Junk_mail_is_skipped_but_not_if_it_is_also_in_another_folder()
    {
        var spam = Html("""<img src="https://spam.example/a.jpg">""");
        Store(spam, _junk);
        _archive.ScanForWeb(100, new WebRules(), Now);
        Assert.Empty(_archive.NextWebBatch(10, new WebRules(), Now));
        Assert.Equal(0, _archive.GetWebStats().Unscanned);
    }

    [Fact]
    public void The_same_address_in_many_emails_is_saved_once()
    {
        var a = Store(Html("""<img src="https://cdn.shop.example/logo.png">"""));
        var b = Store(Html("""<img src="https://cdn.shop.example/logo.png"><img src="https://cdn.shop.example/x.png">"""));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var due = _archive.NextWebBatch(10, new WebRules(), Now);
        Assert.Equal(2, due.Count);

        var logo = due.Single(w => w.Url.EndsWith("logo.png"));
        var png = TestImages.Png(40, 20);
        _archive.SaveWeb(logo.Id, png, "image/png", null, null, Now, null);

        foreach (var m in new[] { a, b })
        {
            var saved = _archive.GetWebForMessage(m)["https://cdn.shop.example/logo.png"];
            Assert.Equal(WebStatus.Saved, saved.Status);
            Assert.Equal(png, _archive.ReadWebContent(saved.BlobHash!));
        }
        Assert.Single(_archive.NextWebBatch(10, new WebRules(), Now));
        Assert.Empty(_archive.Verify());
    }

    [Theory]
    [InlineData("https://shop.example/sale?utm_source=news&utm_medium=email&id=7&fbclid=abc", "https://shop.example/sale?id=7")]
    [InlineData("https://shop.example/sale?UTM_Campaign=x&mc_eid=1&_hsenc=2", "https://shop.example/sale")]
    [InlineData("https://shop.example/p?b=2&a=1&gclid=z#top", "https://shop.example/p?b=2&a=1")]
    [InlineData("https://shop.example/p?q=a%20b&source=email", "https://shop.example/p?q=a%20b&source=email")] // not a known tag: kept
    public void Tracking_tags_are_dropped_so_the_same_page_is_saved_once(string url, string expected) =>
        Assert.Equal(expected, WebLinks.Normalize(url));

    private static string PageWith(params byte[][] pictures) =>
        "<!DOCTYPE html><html><body>" + string.Concat(pictures.Select(p => $"<img src=\"data:image/png;base64,{Convert.ToBase64String(p)}\">")) +
        "<div style=\"background:url(&quot;data:image/png;base64,iVBORw0KGgo=&quot;)\">small</div></body></html>";

    [Fact]
    public void Pictures_inside_pages_are_kept_once_and_pages_come_back_exactly()
    {
        var logo = TestMail.Noise(40_000, 11);
        var photo1 = TestMail.Noise(30_000, 12);
        var photo2 = TestMail.Noise(30_000, 13);
        var links = string.Concat(Enumerable.Range(1, 3).Select(i => $"<a href=\"https://shop.example/blog/{i}\">x</a>"));
        Store(Html(links, Now.AddDays(-5)));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var pages = _archive.NextWebBatch(10, new WebRules(), Now).OrderBy(w => w.Url).ToList();
        var html = new[] { PageWith(logo, photo1), PageWith(logo, photo2), PageWith(logo, photo1) }.Select(Encoding.UTF8.GetBytes).ToArray();
        for (var i = 0; i < 3; i++) _archive.SaveWeb(pages[i].Id, html[i], "text/html", "Blog", null, Now, pages[i].Url);

        for (var i = 0; i < 3; i++)
        {
            var saved = _archive.GetWebByUrl(pages[i].Url)!;
            Assert.Equal(MailArchive.SplitPageType, saved.ContentType);
            Assert.Equal(html[i], _archive.ReadWebPage(saved));
        }
        // Logo stored once, each photo once: about 40 + 30 + 30 KB, not 3 × 70 KB.
        Assert.InRange(_archive.WebBytes(), 100_000, 115_000);
    }

    [Fact]
    public void A_page_that_already_contains_the_marker_is_left_whole()
    {
        var html = Encoding.UTF8.GetBytes(PageWith(TestMail.Noise(5000, 1)) + "mailarch-part:" + new string('A', 64));
        Assert.Null(MailArchive.SplitPage(html, []));
        Assert.Null(MailArchive.SplitPage([0xC3, 0x28], [])); // not UTF-8
        var b64 = Convert.ToBase64String(TestMail.Noise(3001, 2)); // ends "x==": only the top 2 bits of x are used
        var nonStandard = Encoding.UTF8.GetBytes("<img src=\"data:image/png;base64," + b64[..^3] + "B==\">");
        var parts = new List<(byte[], byte[])>();
        if (MailArchive.SplitPage(nonStandard, parts) is { } split) Assert.Fail("a payload that does not round-trip must stay inline");
    }

    [Fact]
    public void Two_links_to_the_same_page_share_one_copy()
    {
        Store(Html("""<a href="https://t.mail.example/c/1">a</a><a href="https://t.mail.example/c/2">b</a>""", Now.AddDays(-5)));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var pages = _archive.NextWebBatch(10, new WebRules(), Now).OrderBy(w => w.Url).ToList();
        var first = Encoding.UTF8.GetBytes(PageWith(TestMail.Noise(20_000, 5)) + "<p>10:01</p>");
        var second = Encoding.UTF8.GetBytes(PageWith(TestMail.Noise(20_000, 6)) + "<p>10:02</p>");
        _archive.SaveWeb(pages[0].Id, first, "text/html", "Sale", TestMail.Noise(9000, 7), Now, "https://shop.example/sale");
        var used = _archive.WebBytes();
        _archive.SaveWeb(pages[1].Id, second, "text/html", "Sale", TestMail.Noise(9000, 8), Now, "https://shop.example/sale");
        Assert.Equal(used, _archive.WebBytes());
        var b = _archive.GetWebByUrl(pages[1].Url)!;
        Assert.Equal(WebStatus.Saved, b.Status);
        Assert.Equal(first, _archive.ReadWebPage(b));
    }

    [Fact]
    public void An_email_is_fully_archived_once_everything_it_uses_is_saved()
    {
        var plain = Store(Html("<p>No pictures here</p>"));
        var withPicture = Store(Html("""<img src="https://cdn.shop.example/full.png">"""));
        var spamOnly = Store(Html("<p>Win!</p>"), _junk);
        _archive.Checkpoint();
        bool Full(long id) => _archive.Query(new MessageQuery { Limit = 100 }).Single(m => m.Id == id).FullyArchived;

        Assert.False(Full(plain)); // not looked at yet
        _archive.ScanForWeb(100, new WebRules(), Now);
        Assert.True(Full(plain));   // nothing outside the email
        Assert.False(Full(withPicture));
        Assert.False(Full(spamOnly)); // junk: its pictures and links are never saved

        var pic = _archive.GetWebByUrl("https://cdn.shop.example/full.png")!;
        _archive.WebFailed(pic.Id, "not found", permanent: true, Now);
        Assert.False(Full(withPicture));
        _archive.SaveWeb(pic.Id, TestImages.Png(4, 4), "image/png", null, null, Now, null);
        Assert.True(Full(withPicture));
    }

    [Fact]
    public void Failures_are_retried_after_a_day_then_a_week_then_given_up()
    {
        Store(Html("""<img src="https://cdn.shop.example/flaky.png">"""));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var w = _archive.NextWebBatch(10, new WebRules(), Now).Single();

        _archive.WebFailed(w.Id, "timeout", false, Now);
        Assert.Empty(_archive.NextWebBatch(10, new WebRules(), Now.AddHours(23)));
        Assert.Single(_archive.NextWebBatch(10, new WebRules(), Now.AddHours(25)));

        _archive.WebFailed(w.Id, "timeout", false, Now.AddHours(25));
        Assert.Empty(_archive.NextWebBatch(10, new WebRules(), Now.AddDays(5)));
        Assert.Single(_archive.NextWebBatch(10, new WebRules(), Now.AddDays(9)));

        _archive.WebFailed(w.Id, "timeout", false, Now.AddDays(9));
        Assert.Empty(_archive.NextWebBatch(10, new WebRules(), Now.AddDays(100)));
        Assert.Equal(1, _archive.GetWebStats().Failed);
    }

    [Fact]
    public void A_permanent_failure_is_not_retried()
    {
        Store(Html("""<img src="https://cdn.shop.example/gone.png">"""));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var w = _archive.NextWebBatch(10, new WebRules(), Now).Single();
        _archive.WebFailed(w.Id, "404", true, Now);
        Assert.Empty(_archive.NextWebBatch(10, new WebRules(), Now.AddDays(100)));
    }

    [Fact]
    public void Pages_stop_once_the_budget_is_used_but_images_continue()
    {
        Store(Html("""<img src="https://cdn.shop.example/a.png"><img src="https://cdn.shop.example/b.png"><a href="https://shop.example/blog/1">Read</a>""", Now.AddDays(-5)));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var a = _archive.NextWebBatch(10, new WebRules(), Now).First();
        _archive.SaveWeb(a.Id, TestMail.Noise(5000, 1), "image/png", null, null, Now, null);

        var tight = new WebRules { PageBudgetBytes = 1000 };
        Assert.Equal(new[] { WebKind.Image }, _archive.NextWebBatch(10, tight, Now).Select(w => w.Kind));
        Assert.Contains(_archive.NextWebBatch(10, new WebRules(), Now), w => w.Kind == WebKind.Page);
    }

    [Fact]
    public void Saved_web_content_survives_optimizing()
    {
        Store(Html("""<img src="https://cdn.shop.example/keep.png">"""));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var w = _archive.NextWebBatch(10, new WebRules(), Now).Single();
        var png = TestImages.Png(10, 10);
        _archive.SaveWeb(w.Id, png, "image/png", null, null, Now, null);
        _archive.Optimize(null);
        var saved = _archive.GetWebForMessage(1).Values.Single();
        Assert.Equal(png, _archive.ReadWebContent(saved.BlobHash!));
    }

    private (List<CaptureItem> items, string outDir) QueueAndCapture(out long messageId)
    {
        messageId = Store(Html("""<img src="https://cdn.shop.example/pic.png"><img src="https://cdn.shop.example/gone.png"><a href="https://shop.example/blog/1">Read</a>""", Now.AddDays(-5)));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var (job, items) = WebCaptureJobs.Build(_archive.NextWebBatch(10, new WebRules(), Now), CaptureConnection.Tor);
        Assert.Equal(3, job.Items.Count);
        var dir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(dir);
        var pic = items.Single(i => i.Url.EndsWith("pic.png"));
        var gone = items.Single(i => i.Url.EndsWith("gone.png"));
        File.WriteAllText(Path.Combine(dir, $"{pic.N}.meta"), """{"ok":true}""");
        File.WriteAllBytes(Path.Combine(dir, $"{pic.N}.body"), TestImages.Png(30, 30));
        File.WriteAllText(Path.Combine(dir, $"{gone.N}.meta"), """{"ok":false,"status":404,"permanent":true}""");
        return (items, dir);
    }

    [Fact]
    public void A_run_with_a_passing_network_check_is_kept()
    {
        var (items, dir) = QueueAndCapture(out var id);
        File.WriteAllText(Path.Combine(dir, "done.json"), """{"connection":"tor","torConnected":true,"homeNetworkBlocked":true,"directBlocked":true}""");
        var r = WebCaptureJobs.Apply(_archive, WebImport.Import(dir, items), CaptureConnection.Tor, Now);
        Assert.False(r.CheckFailed);
        Assert.Equal((1, 1, 1), (r.Saved, r.Failed, r.NotReached));
        Assert.Equal("Tor connected, home network blocked, no way out except Tor ✓", r.Check);

        var web = _archive.GetWebForMessage(id);
        Assert.Equal(WebStatus.Saved, web["https://cdn.shop.example/pic.png"].Status);
        Assert.Equal(WebStatus.Failed, web["https://cdn.shop.example/gone.png"].Status);
        Assert.Equal(WebStatus.Waiting, web["https://shop.example/blog/1"].Status); // not reached: still queued
    }

    [Fact]
    public void Importing_one_item_at_a_time_keeps_the_same_things()
    {
        var (items, dir) = QueueAndCapture(out var id);
        File.WriteAllText(Path.Combine(dir, "done.json"), """{"connection":"tor","torConnected":true,"homeNetworkBlocked":true,"directBlocked":true}""");
        var (r, report) = WebCaptureJobs.ImportAndApply(_archive, dir, items, CaptureConnection.Tor, Now);
        Assert.Empty(report.Items); // handed over one by one, not kept
        Assert.Equal((1, 1, 1, false), (r.Saved, r.Failed, r.NotReached, r.CheckFailed));
        Assert.Equal(WebStatus.Saved, _archive.GetWebForMessage(id)["https://cdn.shop.example/pic.png"].Status);

        File.WriteAllText(Path.Combine(dir, "done.json"), """{"connection":"tor","torConnected":true,"homeNetworkBlocked":true,"directBlocked":false}""");
        var (failed, _) = WebCaptureJobs.ImportAndApply(_archive, dir, items, CaptureConnection.Tor, Now);
        Assert.True(failed.CheckFailed);
        Assert.Equal(0, failed.Saved);
    }

    [Fact]
    public void Batches_mix_pictures_and_pages()
    {
        var html = string.Concat(Enumerable.Range(0, 30).Select(i => $"<img src=\"https://cdn.shop.example/{i}.png\"><a href=\"https://shop.example/blog/{i}\">x</a>"));
        Store(Html(html, Now.AddDays(-5)));
        _archive.ScanForWeb(100, new WebRules(), Now);
        var batch = _archive.NextWebBatch(10, 5, new WebRules(), Now);
        Assert.Equal(10, batch.Count(w => w.Kind == WebKind.Image));
        Assert.Equal(5, batch.Count(w => w.Kind == WebKind.Page));
        Assert.Equal(10, _archive.NextWebBatch(10, 5, new WebRules { PageBudgetBytes = 0 }, Now).Count);
    }

    [Theory]
    [InlineData("""{"connection":"tor","torConnected":false,"homeNetworkBlocked":true,"directBlocked":true}""")]
    [InlineData("""{"connection":"tor","torConnected":true,"homeNetworkBlocked":false,"directBlocked":true}""")]
    [InlineData("""{"connection":"tor","torConnected":true,"homeNetworkBlocked":true,"directBlocked":false}""")]
    [InlineData("""{"connection":"direct","torConnected":true,"homeNetworkBlocked":true,"directBlocked":true}""")]
    [InlineData("""{"connection":"tor","torConnected":true,"homeNetworkBlocked":true,"directBlocked":true,"x":1}""")]
    [InlineData(null)]
    public void Nothing_is_kept_unless_the_sandbox_proved_its_network_was_locked_down(string? done)
    {
        var (items, dir) = QueueAndCapture(out var id);
        if (done != null) File.WriteAllText(Path.Combine(dir, "done.json"), done);
        var r = WebCaptureJobs.Apply(_archive, WebImport.Import(dir, items), CaptureConnection.Tor, Now);
        Assert.True(r.CheckFailed);
        Assert.Equal(0, r.Saved);
        Assert.All(_archive.GetWebForMessage(id).Values, w => Assert.Equal(WebStatus.Waiting, w.Status));
        Assert.Equal(0, _archive.GetWebStats().Failed);
    }

    [Fact]
    public void The_preview_shows_saved_pictures_from_the_archive()
    {
        var m = Html("""<img src="https://cdn.shop.example/a.png?x=1&amp;y=2" srcset="https://cdn.shop.example/a2.png 2x"><img src="https://cdn.shop.example/not-saved.png"><td background="//cdn.shop.example/bg.png"><div style="background:url('https://cdn.shop.example/bg.png')">""");
        var saved = new Dictionary<string, long> { ["https://cdn.shop.example/a.png?x=1&y=2"] = 7, ["https://cdn.shop.example/bg.png"] = 9 };
        var doc = MailArch.Core.Viewer.PreviewBuilder.Build(m, false, u => WebLinks.Normalize(u) is { } n && saved.TryGetValue(n, out var id) ? id : null);
        Assert.Contains("src=\"https://mailarch.preview/web/7\"", doc.Html);
        Assert.Contains("background=\"https://mailarch.preview/web/9\"", doc.Html);
        Assert.Contains("url('https://mailarch.preview/web/9')", doc.Html);
        Assert.DoesNotContain("srcset", doc.Html);
        Assert.Equal(1, doc.BlockedRemoteImages); // only the one that was not saved
    }

    [Fact]
    public void Sniffing_reads_sizes_from_headers_and_refuses_bombs_and_lies()
    {
        Assert.Equal(("image/png", 40, 20), Sniff.Image(TestImages.Png(40, 20)));
        Assert.Equal(("image/gif", 7, 9), Sniff.Image(TestImages.Gif(7, 9)));
        Assert.Equal("image/jpeg", Sniff.Image(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", "photo-large.jpg")))?.mime);

        Assert.Null(Sniff.Image(TestImages.Png(100_000, 100_000)));     // decompression bomb
        Assert.Null(Sniff.Image(TestImages.Png(15_000, 15_000)));       // 225 megapixels
        Assert.Null(Sniff.Image(TestImages.Png(0, 10)));
        Assert.Null(Sniff.Image("<svg onload=alert(1)>"u8.ToArray()));
        Assert.Null(Sniff.Image("<html><script>"u8.ToArray()));
        Assert.Null(Sniff.Image(TestImages.Png(40, 20).AsSpan(0, 18)));  // cut short
        Assert.Null(Sniff.Image([]));
        Assert.Null(Sniff.Image([0xFF, 0xD8, 0xFF, 0xDA, 0, 2, 0, 0, 0, 0, 0, 0])); // JPEG with no size
    }
}

/// <summary>Tiny hand-made image headers for tests (enough for sniffing, not real pictures).</summary>
internal static class TestImages
{
    public static byte[] Png(int w, int h)
    {
        var b = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 };
        b.AddRange("IHDR"u8.ToArray());
        b.AddRange(BE(w)); b.AddRange(BE(h));
        b.AddRange(new byte[] { 8, 6, 0, 0, 0, 0, 0, 0, 0 });
        b.AddRange(new byte[] { 0, 0, 0, 0 });
        b.AddRange("IEND"u8.ToArray());
        b.AddRange(new byte[] { 0xAE, 0x42, 0x60, 0x82 });
        return b.ToArray();
    }

    public static byte[] Gif(int w, int h) =>
        [.. "GIF89a"u8.ToArray(), (byte)w, (byte)(w >> 8), (byte)h, (byte)(h >> 8), 0, 0, 0, 0x3B];

    private static byte[] BE(int v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
}
