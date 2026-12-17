using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using MimeKit;

namespace MailArch.Core.Web;

/// <summary>A web address an email shows (image) or links to (page).</summary>
public sealed record WebRef(WebKind Kind, string Url);

/// <summary>
/// Finds what to save with an email: the images it shows, and the pages it links to (one level).
/// Errs on the side of leaving things out: links that act when opened (unsubscribe, confirm,
/// sign in, reset password and the like) and tracking pixels are never collected.
/// </summary>
public static partial class WebLinks
{
    public const int MaxImagesPerMessage = 60;
    public const int MaxLinksPerMessage = 40;
    public const int MaxUrlLength = 2048;

    public static List<WebRef> Find(MimeMessage message)
    {
        var html = Safe(() => message.HtmlBody);
        if (string.IsNullOrWhiteSpace(html)) return [];

        // Addresses the sender lists for unsubscribing are never opened, whatever they look like.
        var unsubscribe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in new[] { "List-Unsubscribe", "List-Unsubscribe-Post" })
            foreach (Match m in AngleUrl().Matches(message.Headers[h] ?? ""))
                unsubscribe.Add(Normalize(m.Groups[1].Value) ?? "");

        var doc = new HtmlParser().ParseDocument(html);
        var images = new List<string>();
        var links = new List<string>();

        foreach (var img in doc.QuerySelectorAll("img"))
        {
            if (IsTiny(img.GetAttribute("width")) || IsTiny(img.GetAttribute("height")) || IsTinyStyle(img.GetAttribute("style"))) continue;
            Add(images, img.GetAttribute("src"));
            var srcset = img.GetAttribute("srcset");
            if (!string.IsNullOrEmpty(srcset)) Add(images, srcset.Split(',')[^1].Trim().Split(' ')[0]); // the largest is usually last
        }
        foreach (var el in doc.QuerySelectorAll("[background]")) Add(images, el.GetAttribute("background"));
        foreach (var el in doc.QuerySelectorAll("[style]"))
            foreach (Match m in CssUrl().Matches(el.GetAttribute("style") ?? "")) Add(images, m.Groups[2].Value);
        foreach (var style in doc.QuerySelectorAll("style"))
            foreach (Match m in CssUrl().Matches(style.TextContent)) Add(images, m.Groups[2].Value);

        foreach (var a in doc.QuerySelectorAll("a[href]"))
        {
            var url = Normalize(a.GetAttribute("href"));
            if (url == null || unsubscribe.Contains(url)) continue;
            if (Risky().IsMatch(url) || Risky().IsMatch(a.TextContent ?? "")) continue;
            if (!links.Contains(url)) links.Add(url);
        }

        return images.Where(u => !IsTracker(u)).Distinct().Take(MaxImagesPerMessage).Select(u => new WebRef(WebKind.Image, u))
            .Concat(links.Take(MaxLinksPerMessage).Select(u => new WebRef(WebKind.Page, u)))
            .ToList();
    }

    private static void Add(List<string> list, string? url)
    {
        var u = Normalize(url);
        if (u != null && !list.Contains(u)) list.Add(u);
    }

    /// <summary>Only plain http(s) web addresses to public names; anything else is not fetched.</summary>
    public static string? Normalize(string? url)
    {
        url = url?.Trim();
        if (string.IsNullOrEmpty(url) || url.Length > MaxUrlLength) return null;
        if (url.StartsWith("//")) url = "https:" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        if (!string.IsNullOrEmpty(u.UserInfo)) return null;                 // user:password@host
        if (u.IsLoopback || u.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) return null; // raw addresses: often local
        if (!u.Host.Contains('.') || u.Host.EndsWith(".local") || u.Host.EndsWith(".lan") || u.Host.EndsWith(".internal")) return null;
        var b = new UriBuilder(u) { Fragment = "" };
        b.Query = WithoutTrackingTags(b.Query);
        return b.Uri.AbsoluteUri;
    }

    /// <summary>
    /// Drops the tags newsletters add to say which email a click came from (utm_source and the like),
    /// so the same page linked from many emails is saved once. Everything else in the query is kept as it was.
    /// </summary>
    private static string WithoutTrackingTags(string query)
    {
        if (query.Length <= 1) return "";
        var kept = query.TrimStart('?').Split('&').Where(p =>
        {
            var name = Uri.UnescapeDataString(p.Split('=', 2)[0]).ToLowerInvariant();
            return p.Length > 0 && !name.StartsWith("utm_") && !TrackingTags.Contains(name);
        }).ToArray();
        return kept.Length == 0 ? "" : string.Join("&", kept);
    }

    private static readonly HashSet<string> TrackingTags =
    [
        "fbclid", "gclid", "gclsrc", "dclid", "gbraid", "wbraid", "msclkid", "yclid", "twclid", "ttclid", "li_fat_id", "igshid",
        "mc_cid", "mc_eid", "_hsenc", "_hsmi", "__hssc", "__hstc", "__hsfp", "hsctatracking", "mkt_tok",
        "oly_anon_id", "oly_enc_id", "vero_id", "vero_conv", "_ke", "ck_subscriber_id", "ml_subscriber", "ml_subscriber_hash",
        "s_cid", "spm", "sc_cid", "ss_email_id", "ss_campaign_id", "ss_campaign_name", "ss_campaign_sent_date", "_bta_tid", "_bta_c",
    ];

    private static bool IsTiny(string? v) => int.TryParse(v?.Trim().TrimEnd('x', 'p'), out var n) && n <= 3;

    private static bool IsTinyStyle(string? style) =>
        style != null && TinyStyle().IsMatch(style);

    /// <summary>Open-tracking pixels: these only exist to report that the email was opened.</summary>
    public static bool IsTracker(string url) => Tracker().IsMatch(url);

    private static string? Safe(Func<string?> f)
    {
        try { return f(); }
        catch { return null; }
    }

    [GeneratedRegex(@"<\s*(https?://[^>\s]+)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex AngleUrl();

    [GeneratedRegex(@"url\(\s*(['""]?)(https?://[^'"")\s]+)\1\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrl();

    [GeneratedRegex(@"(?:^|;)\s*(?:width|height)\s*:\s*[0-3](?:\.\d+)?px", RegexOptions.IgnoreCase)]
    private static partial Regex TinyStyle();

    /// <summary>Links that may do something when merely opened. Some safe links are skipped too; that is the intent.</summary>
    [GeneratedRegex(@"unsub|opt[-_ ]?out|preferences|subscription|manage.{0,12}(email|notification|alert)|remove[-_ ]?me|"
                  + @"confirm|verif|validat|activat|approv|accept|decline|reject|deny|cancel|rsvp|invit|"
                  + @"password|passwd|reset|log[-_ ]?in|sign[-_ ]?in|signin|login|logout|sign[-_ ]?out|magic|one[-_ ]?time|"
                  + @"\botp\b|2fa|mfa|[?&](token|auth|key|code|otp|sig|signature|session)=|oauth|"
                  + @"delete|deactivat|close[-_ ]?account|report[-_ ]?(spam|abuse)|block|"
                  + @"pay(ment)?[-_ ]?(now|link)|checkout|order[-_ ]?now|buy[-_ ]?now|"
                  + @"\.(exe|msi|zip|rar|7z|dmg|apk|iso|pdf|docx?|xlsx?|pptx?)($|\?)", RegexOptions.IgnoreCase)]
    public static partial Regex Risky();

    [GeneratedRegex(@"/(open|opened|track(ing)?/open|o|wf/open|beacon|pixel|imp|impression)(\.gif|\.png|/|\?|$)|"
                  + @"[?&](open|pixel|tracking)=|/e/o/|/t\.gif|spacer\.gif|blank\.gif|"
                  + @"\b(mailtrack\.io|pixel\.|track\.|open\.|beacon\.|links\.e\.|t\.e\.|clicks\.|ct\.sendgrid\.net/wf/open|list-manage\.com/track/open|mandrillapp\.com/track/open)",
                  RegexOptions.IgnoreCase)]
    private static partial Regex Tracker();
}
