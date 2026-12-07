using System.Collections.Concurrent;
using MailArch.Core;
using MailArch.Core.Storage;

namespace MailArch.Sync;

public sealed record MailCredentials(string UserName, string Secret, bool IsOAuthToken);

public interface ICredentialSource
{
    Task<MailCredentials> GetAsync(Account account, CancellationToken ct);
}

/// <summary>
/// Turns an account's protected secret into something a server accepts. Passwords are decrypted;
/// OAuth refresh tokens are exchanged for short-lived access tokens, which are cached until they expire.
/// </summary>
public sealed class CredentialService(ISecretProtector protector, OAuthClient oauth, MailArchive archive) : ICredentialSource
{
    private readonly ConcurrentDictionary<long, (string token, DateTimeOffset expires)> _cache = new();

    public async Task<MailCredentials> GetAsync(Account a, CancellationToken ct)
    {
        if (a.ProtectedSecret == null)
            throw new AuthenticationFailedException("No password or sign-in is saved for this account.");
        var secret = protector.Unprotect(a.ProtectedSecret);
        if (a.Auth == AuthKind.Password)
            return new MailCredentials(a.UserName.Length > 0 ? a.UserName : a.Email, secret, false);

        if (_cache.TryGetValue(a.Id, out var c) && c.expires > DateTimeOffset.UtcNow.AddMinutes(2))
            return new MailCredentials(a.Email, c.token, true);

        if (string.IsNullOrEmpty(a.OAuthClientId))
            throw new AuthenticationFailedException("This account needs an OAuth client id. Open the account and sign in again.");
        var tokens = await oauth.RefreshAsync(OAuthEndpoints.For(a.Auth), a.OAuthClientId, a.OAuthClientSecret, secret, ct);
        if (!string.IsNullOrEmpty(tokens.RefreshToken) && tokens.RefreshToken != secret)
        {
            // Providers may rotate refresh tokens; keep the newest one.
            a.ProtectedSecret = protector.Protect(tokens.RefreshToken);
            archive.SaveAccount(a);
        }
        _cache[a.Id] = (tokens.AccessToken, DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, tokens.ExpiresIn)));
        return new MailCredentials(a.Email, tokens.AccessToken, true);
    }

    public void Forget(long accountId) => _cache.TryRemove(accountId, out _);
}

/// <summary>For tests and portable mode: secrets kept as UTF-8. Never used on Windows by default.</summary>
public sealed class PlainSecretProtector : ISecretProtector
{
    public byte[] Protect(string secret) => System.Text.Encoding.UTF8.GetBytes(secret);
    public string Unprotect(byte[] data) => System.Text.Encoding.UTF8.GetString(data);
}
