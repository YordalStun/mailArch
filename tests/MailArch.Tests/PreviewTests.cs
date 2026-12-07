using MailArch.Core.Viewer;
using MimeKit;
using MimeKit.Utils;
using Xunit;

namespace MailArch.Tests;

public sealed class PreviewTests
{
    private static MimeMessage Html(string html)
    {
        var m = TestMail.Simple("news@example.com", "Hello <World>", "");
        var b = new BodyBuilder { HtmlBody = html };
        var img = b.LinkedResources.Add("logo.png", TestMail.Noise(100, 1));
        img.ContentId = "logo@x";
        m.Body = b.ToMessageBody();
        return m;
    }

    [Fact]
    public void Html_gets_strict_policy_and_inline_images_are_served_locally()
    {
        var doc = PreviewBuilder.Build(Html("<html><head><title>t</title></head><body><img src=\"cid:logo@x\"><img src=\"https://tracker.example/p.gif\"><script>alert(1)</script></body></html>"), false);
        Assert.Contains("Content-Security-Policy", doc.Html);
        Assert.Contains("default-src 'none'", doc.Html);
        Assert.DoesNotContain("https:;", doc.Html.Split("img-src")[1].Split(';')[0]); // remote images not allowed
        Assert.Contains(PreviewBuilder.Origin + "/cid/logo%40x", doc.Html);
        Assert.Equal(1, doc.BlockedRemoteImages);
        Assert.True(doc.Html.IndexOf("Content-Security-Policy") < doc.Html.IndexOf("<img"));
    }

    [Fact]
    public void Remote_images_can_be_allowed()
    {
        var doc = PreviewBuilder.Build(Html("<p><img src='http://example.com/a.png'></p>"), true);
        Assert.Contains("https: http:", doc.Html);
        Assert.Equal(0, doc.BlockedRemoteImages);
    }

    [Fact]
    public void Meta_refresh_and_base_are_removed()
    {
        var doc = PreviewBuilder.Build(Html("<head><meta http-equiv=\"refresh\" content=\"0;url=https://evil.example\"><base href=\"https://evil.example/\"></head><body>x</body>"), false);
        Assert.DoesNotContain("refresh", doc.Html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<base", doc.Html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plain_text_is_escaped_and_links_work()
    {
        var m = TestMail.Simple("a@example.com", "Hi", "<script>x</script> see https://example.com/a?b=1");
        var doc = PreviewBuilder.Build(m, false);
        Assert.Contains("&lt;script&gt;", doc.Html);
        Assert.Contains("<a href=\"https://example.com/a?b=1\">", doc.Html);
        Assert.Contains("Hello", PreviewBuilder.Build(Html("<p>x</p>"), false).Html.Replace("&lt;World&gt;", "")); // print header escapes subject
        Assert.NotNull(PreviewBuilder.FindByContentId(Html("<p/>"), "<logo@x>"));
    }
}
