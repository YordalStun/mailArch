using System.Net;
using System.Net.Sockets;
using MailArch.Core.Web;

namespace MailArch.Capture;

internal sealed record ImageResult(bool Ok, int Status, byte[]? Data, string? Type, string? FinalUrl, string? Error, bool Permanent);

/// <summary>Downloads pictures directly (no browser needed), following redirects by hand so each hop is checked.</summary>
internal sealed class Images(HttpClient client)
{
    public async Task<ImageResult> Fetch(string url, long maxBytes, CancellationToken ct, bool testLocal = false)
    {
        var current = new Uri(url);
        for (var hop = 0; hop < 6; hop++)
        {
            if (!testLocal && !Allowed(current)) return new ImageResult(false, 0, null, null, null, "redirected somewhere not allowed", true);
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*,*/*;q=0.8");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            HttpResponseMessage resp;
            try { resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or SocketException)
            {
                return new ImageResult(false, 0, null, null, null, e.Message, false);
            }
            using (resp)
            {
                var status = (int)resp.StatusCode;
                if (status is >= 300 and < 400 && resp.Headers.Location is { } loc)
                {
                    current = loc.IsAbsoluteUri ? loc : new Uri(current, loc);
                    continue;
                }
                if (status is 404 or 410) return new ImageResult(false, status, null, null, null, $"HTTP {status}", true);
                if (status != 200) return new ImageResult(false, status, null, null, null, $"HTTP {status}", false);
                if (resp.Content.Headers.ContentLength > maxBytes) return new ImageResult(false, status, null, null, null, "too big", true);

                var buffer = new MemoryStream();
                try
                {
                    await using var s = await resp.Content.ReadAsStreamAsync(cts.Token);
                    var chunk = new byte[81920];
                    int n;
                    while ((n = await s.ReadAsync(chunk, cts.Token)) > 0)
                    {
                        buffer.Write(chunk, 0, n);
                        if (buffer.Length > maxBytes) return new ImageResult(false, status, null, null, null, "too big", true);
                    }
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
                {
                    return new ImageResult(false, status, null, null, null, e.Message, false);
                }
                var data = buffer.ToArray();
                var img = Sniff.Image(data);
                return img == null
                    ? new ImageResult(false, status, null, null, null, "not a picture", true)
                    : new ImageResult(true, status, data, img.Value.mime, current.AbsoluteUri, null, false);
            }
        }
        return new ImageResult(false, 0, null, null, null, "too many redirects", true);
    }

    /// <summary>Web addresses only, to names (not raw addresses) that are not this machine or the home network.</summary>
    public static bool Allowed(Uri u)
    {
        if (!u.IsAbsoluteUri || u.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(u.UserInfo)) return false;
        if (u.IsLoopback || u.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6) return false;
        var host = u.Host.ToLowerInvariant();
        return host.Contains('.') && !host.EndsWith(".local") && !host.EndsWith(".lan") && !host.EndsWith(".internal")
               && !host.EndsWith(".localhost") && !host.EndsWith(".home.arpa");
    }
}
