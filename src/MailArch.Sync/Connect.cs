using System.Net;
using MailArch.Core;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Security;

namespace MailArch.Sync;

public static class Connect
{
    public static bool IsLoopback(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    public static SecureSocketOptions Options(Account a) => a.Security switch
    {
        Security.SslOnConnect => SecureSocketOptions.SslOnConnect,
        Security.StartTls => SecureSocketOptions.StartTls,
        Security.None when IsLoopback(a.Host) => SecureSocketOptions.None,
        _ => throw new InvalidOperationException("Unencrypted connections are only allowed to this computer (for Proton Mail Bridge)."),
    };

    private static void Prepare(IMailService client, Account a)
    {
        client.Timeout = 120_000;
        // Proton Mail Bridge uses a self-signed certificate on 127.0.0.1. Only trust that for loopback hosts.
        if (IsLoopback(a.Host))
            client.ServerCertificateValidationCallback = (_, _, _, _) => true;
    }

    private static async Task AuthAsync(IMailService client, MailCredentials c, CancellationToken ct)
    {
        try
        {
            if (c.IsOAuthToken)
                await client.AuthenticateAsync(new SaslMechanismOAuth2(c.UserName, c.Secret), ct);
            else
                await client.AuthenticateAsync(c.UserName, c.Secret, ct);
        }
        catch (MailKit.Security.AuthenticationException e)
        {
            throw new AuthenticationFailedException("The server rejected the sign-in: " + e.Message);
        }
    }

    public static async Task<ImapClient> ImapAsync(Account a, MailCredentials c, CancellationToken ct)
    {
        var client = new ImapClient();
        try
        {
            Prepare(client, a);
            await client.ConnectAsync(a.Host, a.Port, Options(a), ct);
            await AuthAsync(client, c, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static async Task<Pop3Client> Pop3Async(Account a, MailCredentials c, CancellationToken ct)
    {
        var client = new Pop3Client();
        try
        {
            Prepare(client, a);
            await client.ConnectAsync(a.Host, a.Port, Options(a), ct);
            await AuthAsync(client, c, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Checks that an account's settings work without downloading anything.</summary>
    public static async Task<string> TestAsync(Account a, MailCredentials c, CancellationToken ct)
    {
        if (a.Provider == ProviderKind.ForwardReceiver)
            return await Receiver.ReceiverSync.TestAsync(a, c, ct);
        if (a.Provider == ProviderKind.Pop3)
        {
            using var pop = await Pop3Async(a, c, ct);
            var n = pop.Count;
            await pop.DisconnectAsync(true, ct);
            return $"Connected. {n:N0} messages in the inbox.";
        }
        using var imap = await ImapAsync(a, c, ct);
        var folders = new List<IMailFolder>();
        foreach (var ns in imap.PersonalNamespaces)
            folders.AddRange(await imap.GetFoldersAsync(ns, false, ct));
        await imap.DisconnectAsync(true, ct);
        return $"Connected. Found {folders.Count:N0} folders.";
    }
}
