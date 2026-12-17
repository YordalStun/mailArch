using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace MailArch.Core.Viewer;

public sealed class PreviewDocument
{
    public string Html { get; init; } = "";
    /// <summary>Number of images that point at the internet and were blocked.</summary>
    public int BlockedRemoteImages { get; init; }
}

/// <summary>
/// Turns a message into a self-contained, safe HTML page for the preview pane:
/// a strict Content-Security-Policy (no scripts, no remote loads unless allowed),
/// inline images served from the message itself, and a header block used when printing to PDF.
/// </summary>
public static partial class PreviewBuilder
{
    public const string Origin = "https://mailarch.preview";

    /// <param name="archived">Finds a saved copy of a picture by its web address (the id to serve at /web/id), or null.</param>
    public static PreviewDocument Build(MimeMessage m, bool allowRemoteImages, Func<string, long?>? archived = null)
    {
        string body;
        var remote = 0;
        var html = SafeGet(() => m.HtmlBody);
        if (!string.IsNullOrEmpty(html))
        {
            body = MetaRefresh().Replace(html, "");
            body = BaseTag().Replace(body, "");
            if (archived != null)
            {
                // Pictures saved with the email are shown from the archive, as they looked then.
                body = ImageRef().Replace(body, x =>
                {
                    var id = archived(WebUtility.HtmlDecode(x.Groups["u"].Value));
                    return id is long i ? x.Groups["pre"].Value + Origin + "/web/" + i : x.Value;
                });
                body = Srcset().Replace(body, "");
            }
            remote = RemoteImage().Matches(body).Count;
            body = CidRef().Replace(body, x => Origin + "/cid/" + Uri.EscapeDataString(x.Groups[1].Value.Trim()));
        }
        else
        {
            var text = SafeGet(() => m.TextBody) ?? "";
            body = "<pre class=\"ma-text\">" + Linkify(WebUtility.HtmlEncode(text)) + "</pre>";
        }

        var imgSrc = allowRemoteImages ? $"{Origin} data: https: http:" : $"{Origin} data:";
        var csp = $"default-src 'none'; img-src {imgSrc}; style-src 'unsafe-inline' {Origin}; font-src data: {Origin}; media-src 'none'; form-action 'none'";
        var head = $$"""
            <meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="{{csp}}">
            <meta name="referrer" content="no-referrer">
            <style>
              html{background:#fff} body{margin:16px;color:#1b1b1b;font:14px/1.5 "Segoe UI",sans-serif;overflow-wrap:anywhere}
              .ma-text{white-space:pre-wrap;font:14px/1.55 "Segoe UI",sans-serif;margin:0}
              img{max-width:100%;height:auto}
              .ma-print{display:none}
              @media print{ .ma-print{display:block;border-bottom:1px solid #ccc;margin:0 0 16px;padding:0 0 10px;font:12px/1.5 "Segoe UI",sans-serif} .ma-print h1{font-size:18px;margin:0 0 6px} }
            </style>
            """;
        var printHeader = "<div class=\"ma-print\"><h1>" + WebUtility.HtmlEncode(m.Subject ?? "") + "</h1>" +
                          Line("From", m.From.ToString()) + Line("To", m.To.ToString()) +
                          (m.Cc.Count > 0 ? Line("Cc", m.Cc.ToString()) : "") +
                          Line("Date", m.Date == DateTimeOffset.MinValue ? "" : m.Date.LocalDateTime.ToString("f")) + "</div>";

        string doc;
        var headOpen = HeadOpen().Match(body);
        var bodyOpen = BodyOpen().Match(body);
        if (headOpen.Success)
        {
            doc = body.Insert(headOpen.Index + headOpen.Length, head);
            var b = BodyOpen().Match(doc);
            doc = b.Success ? doc.Insert(b.Index + b.Length, printHeader) : doc + printHeader;
        }
        else if (bodyOpen.Success)
        {
            doc = "<!DOCTYPE html><html><head>" + head + "</head>" + body.Insert(bodyOpen.Index + bodyOpen.Length, printHeader);
        }
        else
        {
            doc = "<!DOCTYPE html><html><head>" + head + "</head><body>" + printHeader + body + "</body></html>";
        }
        return new PreviewDocument { Html = doc, BlockedRemoteImages = allowRemoteImages ? 0 : remote };
    }

    /// <summary>Finds an inline part by Content-ID for the preview's /cid/ URLs.</summary>
    public static MimePart? FindByContentId(MimeMessage m, string cid)
    {
        cid = cid.Trim('<', '>');
        return m.BodyParts.OfType<MimePart>().FirstOrDefault(p => string.Equals(p.ContentId?.Trim('<', '>'), cid, StringComparison.OrdinalIgnoreCase));
    }

    private static string Line(string label, string value) =>
        $"<div><b>{label}:</b> {WebUtility.HtmlEncode(value)}</div>";

    private static string? SafeGet(Func<string?> f)
    {
        try { return f(); }
        catch { return null; }
    }

    private static string Linkify(string encoded) =>
        Url().Replace(encoded, x => $"<a href=\"{x.Value}\">{x.Value}</a>");

    [GeneratedRegex(@"<meta[^>]+http-equiv\s*=\s*[""']?refresh[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaRefresh();

    [GeneratedRegex(@"<base\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BaseTag();

    [GeneratedRegex(@"cid:([^""'\s>)]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CidRef();

    [GeneratedRegex(@"<img\b[^>]*\bsrc\s*=\s*[""']?\s*https?:(?!//mailarch\.preview/)", RegexOptions.IgnoreCase)]
    private static partial Regex RemoteImage();

    [GeneratedRegex(@"(?<pre>\b(?:src|background)\s*=\s*[""']?\s*|url\(\s*[""']?)(?<u>(?:https?:)?//[^""'\s>)]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ImageRef();

    [GeneratedRegex(@"\ssrcset\s*=\s*(""[^""]*""|'[^']*'|[^\s>]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Srcset();

    [GeneratedRegex(@"<head\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadOpen();

    [GeneratedRegex(@"<body\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BodyOpen();

    [GeneratedRegex(@"https?://[^\s<>""']+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();
}
