using MailArch.Core;

namespace MailArch.Sync;

public sealed record ProviderPreset(
    ProviderKind Kind,
    string DisplayName,
    string Host,
    int Port,
    Security Security,
    AuthKind[] AuthOptions,
    string Help,
    string? AppPasswordUrl = null,
    bool IsPop3 = false);

/// <summary>Known server settings, so most people only type their address and password.</summary>
public static class ProviderPresets
{
    public static readonly IReadOnlyList<ProviderPreset> All =
    [
        new(ProviderKind.Gmail, "Gmail", "imap.gmail.com", 993, Security.SslOnConnect, [AuthKind.OAuthGoogle, AuthKind.Password],
            "Sign in with Google, or use an app password (needs 2-Step Verification).", "https://myaccount.google.com/apppasswords"),
        new(ProviderKind.Microsoft, "Outlook.com / Hotmail", "outlook.office365.com", 993, Security.SslOnConnect, [AuthKind.OAuthMicrosoft],
            "Microsoft requires its sign-in window; passwords are no longer accepted for IMAP. No Microsoft app registration? Use \"Thunderbird on this PC\" instead."),
        new(ProviderKind.Microsoft, "Office 365 / Exchange Online", "outlook.office365.com", 993, Security.SslOnConnect, [AuthKind.OAuthMicrosoft, AuthKind.Password],
            "Use Microsoft sign-in. Your admin may need to allow IMAP for your mailbox."),
        new(ProviderKind.Yahoo, "Yahoo Mail", "imap.mail.yahoo.com", 993, Security.SslOnConnect, [AuthKind.Password],
            "Create an app password in Yahoo account security.", "https://login.yahoo.com/account/security"),
        new(ProviderKind.ICloud, "iCloud Mail", "imap.mail.me.com", 993, Security.SslOnConnect, [AuthKind.Password],
            "Create an app-specific password at appleid.apple.com. The user name is your full iCloud address.", "https://appleid.apple.com/account/manage"),
        new(ProviderKind.ProtonBridge, "Proton Mail (Bridge)", "127.0.0.1", 1143, Security.StartTls, [AuthKind.Password],
            "Install Proton Mail Bridge (paid plans), keep it running, and use the user name and password Bridge shows you, not your Proton password.",
            "https://proton.me/mail/bridge"),
        new(ProviderKind.Aol, "AOL Mail", "imap.aol.com", 993, Security.SslOnConnect, [AuthKind.Password],
            "Create an app password in AOL account security.", "https://login.aol.com/account/security"),
        new(ProviderKind.Zoho, "Zoho Mail", "imap.zoho.com", 993, Security.SslOnConnect, [AuthKind.Password],
            "Enable IMAP in Zoho Mail settings. Use an app password if 2FA is on. EU accounts use imap.zoho.eu."),
        new(ProviderKind.Fastmail, "Fastmail", "imap.fastmail.com", 993, Security.SslOnConnect, [AuthKind.Password],
            "Create an app password with IMAP access in Fastmail settings.", "https://app.fastmail.com/settings/security/apps"),
        new(ProviderKind.Gmx, "GMX", "imap.gmx.com", 993, Security.SslOnConnect, [AuthKind.Password],
            "Enable IMAP in GMX settings first. German accounts use imap.gmx.net."),
        new(ProviderKind.Yandex, "Yandex Mail", "imap.yandex.com", 993, Security.SslOnConnect, [AuthKind.Password],
            "Create an app password for mail in Yandex ID settings."),
        new(ProviderKind.MailCom, "Mail.com", "imap.mail.com", 993, Security.SslOnConnect, [AuthKind.Password],
            "Enable POP3/IMAP in Mail.com settings first."),
        new(ProviderKind.Imap, "Other IMAP server", "", 993, Security.SslOnConnect, [AuthKind.Password],
            "Any IMAP server. Port 993 uses SSL, 143 uses STARTTLS."),
        new(ProviderKind.Pop3, "POP3 server", "", 995, Security.SslOnConnect, [AuthKind.Password],
            "POP3 only sees the inbox. Messages are never deleted from the server.", IsPop3: true),
        new(ProviderKind.Thunderbird, "Thunderbird on this PC", "", 0, Security.None, [],
            "Backs up an account Thunderbird already downloads. Use it for mail MailArch cannot sign in to itself, like Outlook.com without a Microsoft app registration.",
            "https://www.thunderbird.net/"),
        new(ProviderKind.ForwardReceiver, "Forwarded to my domain (Cloudflare)", "", 0, Security.None, [],
            "Forward mail from any provider to an address at your own domain; Cloudflare holds it until MailArch collects it."),
        new(ProviderKind.LocalFolder, "MBOX file or mail folder", "", 0, Security.None, [],
            "Imports MBOX files, Maildir folders or .eml files, and keeps importing new mail added to them."),
    ];

    public static ProviderPreset For(ProviderKind kind) => All.First(p => p.Kind == kind);

    /// <summary>Guesses a preset from an email address domain.</summary>
    public static ProviderPreset? Guess(string email)
    {
        var at = email.LastIndexOf('@');
        if (at < 0) return null;
        var domain = email[(at + 1)..].Trim().ToLowerInvariant();
        return domain switch
        {
            "gmail.com" or "googlemail.com" => For(ProviderKind.Gmail),
            "outlook.com" or "hotmail.com" or "live.com" or "msn.com" or "outlook.co.uk" or "hotmail.co.uk" => All[1],
            "yahoo.com" or "ymail.com" or "rocketmail.com" or "yahoo.co.uk" => For(ProviderKind.Yahoo),
            "icloud.com" or "me.com" or "mac.com" => For(ProviderKind.ICloud),
            "proton.me" or "protonmail.com" or "pm.me" or "protonmail.ch" => For(ProviderKind.ProtonBridge),
            "aol.com" => For(ProviderKind.Aol),
            "zoho.com" or "zohomail.com" => For(ProviderKind.Zoho),
            "fastmail.com" or "fastmail.fm" => For(ProviderKind.Fastmail),
            "gmx.com" or "gmx.net" or "gmx.de" => For(ProviderKind.Gmx),
            "yandex.com" or "yandex.ru" => For(ProviderKind.Yandex),
            "mail.com" => For(ProviderKind.MailCom),
            _ => null,
        };
    }
}
