using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using MailArch.Core;

namespace MailArch.Sync;

public sealed record OAuthEndpoints(string AuthorizeUrl, string TokenUrl, string Scope, IReadOnlyDictionary<string, string> ExtraAuthParams)
{
    public static readonly OAuthEndpoints Google = new(
        "https://accounts.google.com/o/oauth2/v2/auth",
        "https://oauth2.googleapis.com/token",
        "https://mail.google.com/",
        new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "consent" });

    public static readonly OAuthEndpoints Microsoft = new(
        "https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
        "https://login.microsoftonline.com/common/oauth2/v2.0/token",
        "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/POP.AccessAsUser.All offline_access",
        new Dictionary<string, string> { ["prompt"] = "select_account" });

    public static OAuthEndpoints For(AuthKind kind) => kind switch
    {
        AuthKind.OAuthGoogle => Google,
        AuthKind.OAuthMicrosoft => Microsoft,
        _ => throw new ArgumentException("Not an OAuth account."),
    };
}

public sealed class OAuthTokens
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("error_description")] public string? ErrorDescription { get; set; }
}

/// <summary>
/// Desktop OAuth 2.0 with PKCE and a loopback redirect (RFC 8252): the system browser opens the
/// provider's sign-in page and redirects back to a one-shot listener on 127.0.0.1.
/// Users register their own client id, so no secret ships inside the app.
/// </summary>
public sealed class OAuthClient(HttpClient http)
{
    public async Task<OAuthTokens> SignInAsync(OAuthEndpoints ep, string clientId, string? clientSecret, string? loginHint,
        Func<Uri, Task> openBrowser, CancellationToken ct)
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        var port = FreePort();
        var redirect = $"http://localhost:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();

        var q = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirect,
            ["scope"] = ep.Scope,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
        };
        foreach (var kv in ep.ExtraAuthParams) q[kv.Key] = kv.Value;
        if (!string.IsNullOrEmpty(loginHint)) q["login_hint"] = loginHint;
        await openBrowser(new Uri(ep.AuthorizeUrl + "?" + Form(q)));

        HttpListenerContext ctx;
        using (ct.Register(() => listener.Stop()))
        {
            try { ctx = await listener.GetContextAsync(); }
            catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        }

        var p = ctx.Request.QueryString;
        var ok = p["state"] == state && !string.IsNullOrEmpty(p["code"]);
        var page = ok
            ? "<html><body style='font-family:Segoe UI,sans-serif;padding:40px'><h2>MailArch is signed in</h2><p>You can close this tab.</p></body></html>"
            : "<html><body style='font-family:Segoe UI,sans-serif;padding:40px'><h2>Sign-in did not finish</h2><p>Go back to MailArch and try again.</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(page);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        ctx.Response.Close();
        if (!ok) throw new InvalidOperationException(p["error_description"] ?? p["error"] ?? "Sign-in was cancelled.");

        var body = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = p["code"]!,
            ["redirect_uri"] = redirect,
            ["client_id"] = clientId,
            ["code_verifier"] = verifier,
        };
        if (!string.IsNullOrEmpty(clientSecret)) body["client_secret"] = clientSecret;
        return await PostAsync(ep.TokenUrl, body, ct);
    }

    public async Task<OAuthTokens> RefreshAsync(OAuthEndpoints ep, string clientId, string? clientSecret, string refreshToken, CancellationToken ct)
    {
        var body = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = clientId,
        };
        if (!string.IsNullOrEmpty(clientSecret)) body["client_secret"] = clientSecret;
        if (ep == OAuthEndpoints.Microsoft) body["scope"] = ep.Scope;
        return await PostAsync(ep.TokenUrl, body, ct);
    }

    private async Task<OAuthTokens> PostAsync(string url, Dictionary<string, string> body, CancellationToken ct)
    {
        using var resp = await http.PostAsync(url, new FormUrlEncodedContent(body), ct);
        var tokens = await resp.Content.ReadFromJsonAsync<OAuthTokens>(ct) ?? new OAuthTokens();
        if (!resp.IsSuccessStatusCode || string.IsNullOrEmpty(tokens.AccessToken))
            throw new AuthenticationFailedException(tokens.ErrorDescription ?? tokens.Error ?? $"Token request failed ({(int)resp.StatusCode}).");
        return tokens;
    }

    private static string Form(Dictionary<string, string> q) =>
        string.Join("&", q.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>The stored credentials were rejected; the user has to sign in again or fix the password.</summary>
public sealed class AuthenticationFailedException(string message) : Exception(message);
