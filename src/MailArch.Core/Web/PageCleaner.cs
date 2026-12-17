using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;
using MimeKit;

namespace MailArch.Core.Web;

/// <summary>
/// Turns a page saved by the sandbox (MHTML, or plain HTML) into one self-contained HTML file
/// that can do nothing but be looked at:
///  - no scripts, event handlers, frames, plugins, forms, meta refresh or base;
///  - every picture and font is embedded, and only after its bytes prove it is a PNG, JPEG, GIF,
///    WebP or web font (never SVG); anything else that would load from the internet is removed;
///  - links are kept as plain web addresses (the viewer asks before opening any);
///  - CSS is cleaned too (no @import, expression(), bindings or outside url()).
/// The input is untrusted. It is cleaned twice: first rebuilt with only what is kept, then run
/// through an allow-list sanitizer, then checked once more before anything is embedded.
/// </summary>
public static partial class PageCleaner
{
    public const long MaxEmbeddedBytes = 12L * 1024 * 1024;
    public const int MaxResources = 3000;
    public const int MaxTitle = 300;

    public sealed record Result(string Html, string? Title, int Images, int Dropped);

    /// <summary>The policy the cleaned page carries itself, on top of the viewer's own.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; img-src data:; font-src data:; style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'; navigate-to 'none'";

    private static readonly string[] Removed =
    [
        "script", "noscript", "iframe", "frame", "frameset", "object", "embed", "applet", "param", "template", "base",
        "meta", "portal", "svg", "math", "video", "audio", "source", "track", "canvas", "input", "textarea", "select",
        "option", "optgroup", "datalist", "keygen", "output", "dialog", "slot", "link",
    ];

    private static readonly string[] UrlAttributes =
    [
        "src", "srcset", "background", "poster", "data", "action", "formaction", "cite", "longdesc", "usemap", "codebase",
        "profile", "manifest", "icon", "dynsrc", "lowsrc", "ping", "xlink:href", "xml:base", "href", "archive", "classid", "imagesrcset",
    ];

    public static Result? FromMhtml(byte[] mhtml, string pageUrl)
    {
        MimeEntity root;
        try { root = MimeEntity.Load(new MemoryStream(mhtml, writable: false)); }
        catch (Exception e) when (e is FormatException or ParseException or IOException) { return null; }

        var parts = new List<MimePart>();
        foreach (var e in root is Multipart mp ? Flatten(mp) : [root])
        {
            if (e is MimePart p) parts.Add(p);
            if (parts.Count > MaxResources) break;
        }
        var htmlPart = parts.OfType<TextPart>().FirstOrDefault(p => p.IsHtml);
        if (htmlPart == null) return null;

        var baseUri = Absolute(htmlPart.ContentLocation) ?? Absolute(pageUrl);
        var res = new Resources();
        foreach (var p in parts)
        {
            if (p == htmlPart) continue;
            byte[] data;
            try
            {
                using var ms = new MemoryStream();
                p.Content?.DecodeTo(ms);
                data = ms.ToArray();
            }
            catch (Exception e) when (e is FormatException or IOException or InvalidOperationException) { continue; }
            var loc = Absolute(p.ContentLocation, baseUri);
            var isCss = p.ContentType.IsMimeType("text", "css");
            if (loc != null) res.Add(loc.AbsoluteUri, data, isCss, p is TextPart tp ? Safe(() => tp.Text) : null);
            if (!string.IsNullOrEmpty(p.ContentId)) res.Add("cid:" + p.ContentId.Trim('<', '>'), data, isCss, p is TextPart tp2 ? Safe(() => tp2.Text) : null);
        }

        string html;
        try { html = htmlPart.Text ?? ""; }
        catch (Exception e) when (e is FormatException or ArgumentException) { return null; }
        return Clean(new HtmlParser().ParseDocument(html), baseUri, res);
    }

    public static Result? FromHtml(byte[] html, string pageUrl)
    {
        IHtmlDocument doc;
        try { doc = new HtmlParser().ParseDocument(new MemoryStream(html, writable: false)); }
        catch (Exception e) when (e is ArgumentException or IOException) { return null; }
        return Clean(doc, Absolute(pageUrl), new Resources());
    }

    private static IEnumerable<MimeEntity> Flatten(Multipart m)
    {
        foreach (var e in m)
            if (e is Multipart inner) { foreach (var x in Flatten(inner)) yield return x; }
            else yield return e;
    }

    private static Result Clean(IHtmlDocument doc, Uri? baseUri, Resources res)
    {
        var title = Text(doc.Title);
        var token = "mailarch-res-" + Guid.NewGuid().ToString("N")[..12];
        var embed = new Embedder(token, res);

        // 1. Rebuild with only what is kept.
        foreach (var link in doc.QuerySelectorAll("link").ToList())
        {
            var rel = (link.GetAttribute("rel") ?? "").ToLowerInvariant();
            var href = Absolute(link.GetAttribute("href"), baseUri);
            if (rel.Split(' ').Contains("stylesheet") && href != null && res.Css(href.AbsoluteUri) is { } css)
            {
                var style = doc.CreateElement("style");
                var media = link.GetAttribute("media");
                if (!string.IsNullOrEmpty(media)) style.SetAttribute("media", media);
                style.TextContent = embed.Css(css, href, 0);
                link.Replace(style);
            }
        }
        foreach (var tag in Removed)
            foreach (var el in doc.QuerySelectorAll(tag).ToList()) el.Remove();
        foreach (var tag in new[] { "form", "button", "label", "fieldset", "legend" })
            foreach (var el in doc.QuerySelectorAll(tag).ToList()) Rename(doc, el, tag is "button" or "label" ? "span" : "div");

        foreach (var style in doc.QuerySelectorAll("style").ToList())
            style.TextContent = embed.Css(style.TextContent, baseUri, 0);

        foreach (var el in doc.All.ToList())
        {
            var name = el.LocalName;
            string? keepImage = null, keepHref = null, keepBackground = null;
            if (name == "img")
            {
                keepImage = embed.Image(el.GetAttribute("src"), baseUri);
                if (keepImage == null)
                    foreach (var candidate in Srcset(el.GetAttribute("srcset")))
                        if ((keepImage = embed.Image(candidate, baseUri)) != null) break;
            }
            if (el.HasAttribute("background")) keepBackground = embed.Image(el.GetAttribute("background"), baseUri);
            if (name is "a" or "area")
            {
                var u = Absolute(el.GetAttribute("href"), baseUri);
                if (u != null && u.Scheme is "http" or "https" && string.IsNullOrEmpty(u.UserInfo)) keepHref = u.AbsoluteUri;
            }

            foreach (var a in el.Attributes.ToList())
            {
                var n = a.Name.ToLowerInvariant();
                if (n.StartsWith("on") || UrlAttributes.Contains(n) || n is "target" or "rel" or "srcdoc" or "sizes" or "http-equiv"
                    || n.StartsWith("xmlns") || n.Contains(':') || n == "is" || n == "nonce" || n == "integrity")
                    el.RemoveAttribute(a.Name);
            }
            if (keepImage != null) el.SetAttribute("src", keepImage);
            else if (name == "img") embed.Dropped++;
            if (keepBackground != null) el.SetAttribute("background", keepBackground);
            if (keepHref != null) { el.SetAttribute("href", keepHref); el.SetAttribute("rel", "noopener noreferrer"); }

            var inline = el.GetAttribute("style");
            if (!string.IsNullOrEmpty(inline)) el.SetAttribute("style", embed.Css(inline, baseUri, 0));
        }

        // 2. Allow-list sanitizer. Pictures are still short placeholders here, so it checks every address.
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Add("style");
        foreach (var t in new[] { "form", "input", "button", "textarea", "select", "option", "label", "fieldset", "legend" }) sanitizer.AllowedTags.Remove(t);
        sanitizer.AllowedAttributes.Add("class");
        sanitizer.AllowedAttributes.Add("id");
        sanitizer.AllowedAttributes.Add("rel");
        sanitizer.AllowedAttributes.Remove("action");
        sanitizer.AllowedAttributes.Remove("target");
        sanitizer.AllowCssCustomProperties = true;
        foreach (var p in new[] { "src", "font-display", "unicode-range", "font-feature-settings", "font-variation-settings", "font-stretch" })
            sanitizer.AllowedCssProperties.Add(p);
        sanitizer.AllowedSchemes.Clear();
        sanitizer.AllowedSchemes.Add("http");
        sanitizer.AllowedSchemes.Add("https");
        sanitizer.AllowedSchemes.Add(token);
        sanitizer.AllowedAtRules.Add(AngleSharp.Css.Dom.CssRuleType.FontFace);
        sanitizer.AllowedAtRules.Add(AngleSharp.Css.Dom.CssRuleType.Supports);
        sanitizer.AllowedAtRules.Remove(AngleSharp.Css.Dom.CssRuleType.Import);
        sanitizer.FilterUrl += (_, e) =>
        {
            var u = e.SanitizedUrl ?? "";
            var isLink = e.Tag?.LocalName is "a" or "area";
            e.SanitizedUrl = embed.IsPlaceholder(u) && !isLink ? u
                : isLink && (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? u
                : null;
        };
        var sanitized = sanitizer.SanitizeDocument(doc.DocumentElement.OuterHtml);

        // 3. Check once more, independently, then embed the pictures and fonts.
        var final = new HtmlParser().ParseDocument(sanitized);
        foreach (var el in final.All.ToList())
        {
            if (Removed.Contains(el.LocalName)) { el.Remove(); continue; }
            foreach (var a in el.Attributes.ToList())
            {
                var n = a.Name.ToLowerInvariant();
                var ok = n switch
                {
                    _ when n.StartsWith("on") => false,
                    "href" => el.LocalName is "a" or "area" && (a.Value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || a.Value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)),
                    "src" or "background" => embed.IsPlaceholder(a.Value),
                    "style" => true,
                    _ => !UrlAttributes.Contains(n) && !a.Value.Contains("javascript:", StringComparison.OrdinalIgnoreCase),
                };
                if (!ok) el.RemoveAttribute(a.Name);
                else if (n == "style") el.SetAttribute("style", embed.CheckCss(a.Value));
            }
        }
        foreach (var style in final.QuerySelectorAll("style")) style.TextContent = embed.CheckCss(style.TextContent);

        var head = final.Head ?? final.DocumentElement.AppendChild(final.CreateElement("head")) as IElement;
        var csp = final.CreateElement("meta");
        csp.SetAttribute("http-equiv", "Content-Security-Policy");
        csp.SetAttribute("content", ContentSecurityPolicy);
        var charset = final.CreateElement("meta");
        charset.SetAttribute("charset", "utf-8");
        head!.Prepend(charset, csp);
        if (title != null && final.QuerySelector("title") == null)
        {
            var t = final.CreateElement("title");
            t.TextContent = title;
            head.AppendChild(t);
        }

        var output = "<!DOCTYPE html>\n" + final.DocumentElement.OuterHtml;
        return new Result(embed.Fill(output), title, embed.Embedded, embed.Dropped);
    }

    private static void Rename(IDocument doc, IElement el, string to)
    {
        var n = doc.CreateElement(to);
        foreach (var keep in new[] { "class", "style", "id" })
            if (el.GetAttribute(keep) is { } v) n.SetAttribute(keep, v);
        while (el.FirstChild != null) n.AppendChild(el.FirstChild);
        el.Replace(n);
    }

    private static IEnumerable<string> Srcset(string? srcset)
    {
        if (string.IsNullOrWhiteSpace(srcset)) yield break;
        foreach (var c in srcset.Split(',').Reverse()) // the largest is usually last
        {
            var u = c.Trim().Split(' ')[0];
            if (u.Length > 0) yield return u;
        }
    }

    internal static Uri? Absolute(string? url, Uri? baseUri = null)
    {
        url = url?.Trim();
        if (string.IsNullOrEmpty(url) || url.Length > WebLinks.MaxUrlLength && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is not "file") return u;
        if (baseUri != null && Uri.TryCreate(baseUri, url, out var r)) return r;
        return null;
    }

    private static Uri? Absolute(Uri? u, Uri? baseUri) =>
        u == null ? null : u.IsAbsoluteUri ? u : baseUri != null && Uri.TryCreate(baseUri, u, out var r) ? r : null;

    private static Uri? Absolute(Uri? u) => u is { IsAbsoluteUri: true } ? u : null;

    /// <summary>Plain text: no control characters, trimmed, length-limited.</summary>
    public static string? Text(string? s, int max = MaxTitle)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var sb = new StringBuilder(Math.Min(s.Length, max));
        foreach (var c in s)
        {
            if (sb.Length >= max) break;
            if (char.IsControl(c) || c is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069')
                { if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' '); }
            else sb.Append(c);
        }
        var t = Spaces().Replace(sb.ToString(), " ").Trim();
        return t.Length == 0 ? null : t;
    }

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    private static T? Safe<T>(Func<T> f) where T : class
    {
        try { return f(); }
        catch { return null; }
    }

    /// <summary>Parts of the saved page, by address.</summary>
    private sealed class Resources
    {
        private readonly Dictionary<string, (byte[] data, bool css, string? text)> _map = new(StringComparer.Ordinal);
        public void Add(string key, byte[] data, bool css, string? text)
        {
            if (_map.Count < MaxResources) _map.TryAdd(key, (data, css, text));
        }
        public byte[]? Bytes(string key) => _map.TryGetValue(key, out var v) ? v.data : null;
        public string? Css(string key) => _map.TryGetValue(key, out var v) && v.css ? v.text ?? Encoding.UTF8.GetString(v.data) : null;
    }

    /// <summary>Hands out a placeholder for each proven picture or font, and fills them in at the very end.</summary>
    private sealed partial class Embedder(string token, Resources res)
    {
        private readonly List<string> _data = [];
        private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);
        private long _bytes;
        public int Embedded => _data.Count;
        public int Dropped;

        public bool IsPlaceholder(string? v) => v != null && Regex.IsMatch(v, "^" + token + @":\d{1,6}$");

        public string? Image(string? url, Uri? baseUri) => Embed(url, baseUri, font: false);

        private string? Embed(string? url, Uri? baseUri, bool font)
        {
            if (IsPlaceholder(url)) return url; // already done (a stylesheet brought in from a <link>)
            var u = Absolute(url, baseUri);
            if (u == null) return null;
            var key = u.Scheme == "data" ? null : u.AbsoluteUri;
            if (key != null && _byKey.TryGetValue(key, out var known)) return $"{token}:{known}";
            var bytes = u.Scheme == "data" ? DataUri(url!) : res.Bytes(key!);
            if (bytes == null) return null;
            var mime = font ? Sniff.Font(bytes) ?? Sniff.Image(bytes)?.mime : Sniff.Image(bytes)?.mime;
            if (mime == null) return null;
            if (_bytes + bytes.Length > MaxEmbeddedBytes) { Dropped++; return null; }
            _bytes += bytes.Length;
            _data.Add($"data:{mime};base64,{Convert.ToBase64String(bytes)}");
            if (key != null) _byKey[key] = _data.Count - 1;
            return $"{token}:{_data.Count - 1}";
        }

        /// <summary>Decodes a base64 data: address the page itself used; anything else is not kept.</summary>
        private static byte[]? DataUri(string url)
        {
            var comma = url.IndexOf(',');
            if (comma < 0 || !url[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;
            try { return Convert.FromBase64String(Uri.UnescapeDataString(url[(comma + 1)..].Trim())); }
            catch (FormatException) { return null; }
        }

        /// <summary>Rewrites url() to placeholders (or removes it), inlines or removes @import.</summary>
        public string Css(string? css, Uri? baseUri, int depth)
        {
            if (string.IsNullOrEmpty(css)) return "";
            if (css.Length > 2_000_000) css = css[..2_000_000];
            css = CssComment().Replace(css, " ");
            css = CssImport().Replace(css, m =>
            {
                var target = Absolute(m.Groups["u"].Value, baseUri);
                return depth < 2 && target != null && res.Css(target.AbsoluteUri) is { } imported ? Css(imported, target, depth + 1) : "";
            });
            var fontFace = false;
            return CssUrl().Replace(css, m =>
            {
                // Inside @font-face, url() is a font; elsewhere a picture.
                fontFace = css.LastIndexOf("@font-face", m.Index, StringComparison.OrdinalIgnoreCase) > css.LastIndexOf('}', Math.Max(0, m.Index - 1));
                var p = Embed(m.Groups["u"].Value.Replace("\\", ""), baseUri, fontFace);
                return p != null ? $"url(\"{p}\")" : "none";
            });
        }

        /// <summary>The last check on CSS: if anything able to load or run is left, the CSS is dropped.</summary>
        public string CheckCss(string? css)
        {
            if (string.IsNullOrEmpty(css)) return "";
            // Look at it the way a browser would: escapes undone, so "u\72l(" is seen as "url(".
            var decoded = CssEscape().Replace(css, m => m.Groups[1].Success
                ? (int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.HexNumber, null, out var c) && c is > 0 and < 0x110000 && c is < 0xD800 or > 0xDFFF ? char.ConvertFromUtf32(c) : "\uFFFD")
                : m.Groups[2].Value);
            var stripped = CssUrlPlaceholder().Replace(decoded, m => IsPlaceholder(m.Groups["u"].Value) ? "" : m.Value);
            return CssDanger().IsMatch(stripped) ? "" : css;
        }

        public string Fill(string html) => Regex.Replace(html, token + @":(\d{1,6})", m =>
        {
            var i = int.Parse(m.Groups[1].Value);
            return i < _data.Count ? _data[i] : "";
        });

        [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
        private static partial Regex CssComment();

        [GeneratedRegex(@"@import\s+(?:url\(\s*)?['""]?(?<u>[^'"")\s;]*)['""]?\s*\)?[^;]*;?", RegexOptions.IgnoreCase)]
        private static partial Regex CssImport();

        [GeneratedRegex(@"url\(\s*(?<q>['""]?)(?<u>.*?)\k<q>\s*\)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex CssUrl();

        [GeneratedRegex(@"url\(\s*['""]?(?<u>[^'"")]*)['""]?\s*\)", RegexOptions.IgnoreCase)]
        private static partial Regex CssUrlPlaceholder();

        [GeneratedRegex(@"\\(?:([0-9a-fA-F]{1,6})\s?|(.))", RegexOptions.Singleline)]
        private static partial Regex CssEscape();

        [GeneratedRegex(@"url\s*\(|@import|expression\s*\(|javascript:|vbscript:|-moz-binding|behavior\s*:|image-set|image\s*\(|src\s*\(|element\s*\(|cross-fade|paint\s*\(", RegexOptions.IgnoreCase)]
        private static partial Regex CssDanger();
    }
}
