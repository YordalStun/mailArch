using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace MailArch.Sync.Receiver;

public sealed record ReceiverItem(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("to")] string? To,
    [property: JsonPropertyName("from")] string? From,
    [property: JsonPropertyName("subject")] string? Subject,
    [property: JsonPropertyName("received")] DateTimeOffset? Received,
    [property: JsonPropertyName("uploaded")] DateTimeOffset? Uploaded);

public sealed record ReceiverAddress(
    [property: JsonPropertyName("address")] string Address,
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("bytes")] long Bytes);

public sealed record ReceiverInfo(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("addresses")] List<ReceiverAddress> Addresses);

/// <summary>Talks to the MailArch Forward Receiver Worker (receiver/cloudflare/worker.js).</summary>
public sealed class ReceiverClient
{
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromMinutes(2) };
    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly string _token;

    public ReceiverClient(string url, string token, HttpClient? http = null)
    {
        _http = http ?? Shared;
        _base = Normalize(url);
        _token = token.Trim();
    }

    /// <summary>Accepts "x.workers.dev", "https://x.workers.dev/" and similar.</summary>
    public static Uri Normalize(string url)
    {
        url = url.Trim();
        if (!url.Contains("://")) url = "https://" + url;
        var u = new Uri(url.TrimEnd('/') + "/");
        if (u.Scheme != Uri.UriSchemeHttps && !u.IsLoopback)
            throw new ArgumentException("The receiver address must start with https://");
        return u;
    }

    public async Task<ReceiverInfo> InfoAsync(CancellationToken ct) =>
        (await SendAsync<ReceiverInfo>(HttpMethod.Get, "api/info", null, ct))!;

    /// <summary>Everything waiting for one address (or every address when null), oldest first.</summary>
    public async Task<List<ReceiverItem>> ListAsync(string? address, CancellationToken ct)
    {
        var all = new List<ReceiverItem>();
        string? cursor = null;
        do
        {
            var q = "api/list?limit=1000" + (address == null ? "" : "&address=" + Uri.EscapeDataString(address.Trim().ToLowerInvariant()))
                    + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await SendAsync<ListPage>(HttpMethod.Get, q, null, ct);
            all.AddRange(page!.Items);
            cursor = page.Cursor;
        } while (cursor != null);
        return all.OrderBy(i => i.Received ?? i.Uploaded ?? DateTimeOffset.MinValue).ThenBy(i => i.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>The message's bytes, or null when it is gone. Workers KV can still list a key for up
    /// to a minute after it was deleted, so a listed message that is missing is not an error.</summary>
    public async Task<byte[]?> GetRawAsync(string key, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, "api/raw?key=" + Uri.EscapeDataString(key));
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (res.StatusCode == HttpStatusCode.NotFound
            && res.Content.Headers.ContentType?.MediaType == "application/json") return null;
        await Check(res, ct);
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task DeleteAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        // The Worker deletes from KV one key at a time, so it takes at most 100 per request.
        for (var i = 0; i < keys.Count; i += 100)
            await SendAsync<object>(HttpMethod.Post, "api/delete", new { keys = keys.Skip(i).Take(100).ToArray() }, ct);
    }

    private sealed record ListPage(
        [property: JsonPropertyName("items")] List<ReceiverItem> Items,
        [property: JsonPropertyName("cursor")] string? Cursor);

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var req = new HttpRequestMessage(method, new Uri(_base, path));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return req;
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var req = Request(method, path);
        if (body != null) req.Content = JsonContent.Create(body);
        using var res = await _http.SendAsync(req, ct);
        await Check(res, ct);
        return await res.Content.ReadFromJsonAsync<T>(ct);
    }

    private static async Task Check(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        var text = await res.Content.ReadAsStringAsync(ct);
        if (res.StatusCode == HttpStatusCode.Unauthorized)
            throw new AuthenticationFailedException("The receiver refused the token. Run the Cloudflare setup again, or paste the current token into this account.");
        if (res.StatusCode == HttpStatusCode.NotFound && text.Contains("<html", StringComparison.OrdinalIgnoreCase))
            throw new ReceiverException("Nothing answers at this address. Check the receiver's https://….workers.dev address.");
        if ((int)res.StatusCode >= 500 || res.StatusCode == HttpStatusCode.TooManyRequests)
            throw new HttpRequestException($"The receiver answered {(int)res.StatusCode}; will retry.", null, res.StatusCode);
        throw new ReceiverException($"The receiver answered {(int)res.StatusCode}: {Short(text)}");
    }

    private static string Short(string s) => s.Length > 200 ? s[..200] + "…" : s;
}

/// <summary>A receiver problem that retrying will not fix.</summary>
public sealed class ReceiverException(string message) : Exception(message);
