using System.Security.Cryptography;
using System.Text;
using MailArch.Core;

namespace MailArch.App.Services;

/// <summary>
/// Encrypts passwords and tokens with Windows DPAPI for the current user: only this Windows
/// account on this PC can decrypt them. Copying the archive to another PC does not copy usable secrets.
/// </summary>
public sealed class DpapiProtector : ISecretProtector
{
    private static readonly byte[] Entropy = "MailArch secret v1"u8.ToArray();

    public byte[] Protect(string secret) =>
        ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), Entropy, DataProtectionScope.CurrentUser);

    public string Unprotect(byte[] data)
    {
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            throw new MailArch.Sync.AuthenticationFailedException(
                "The saved password can't be read on this Windows account. Open the account and enter it again.");
        }
    }
}
