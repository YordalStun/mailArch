namespace MailArch.Core;

/// <summary>Which kind of server or service an account talks to.</summary>
public enum ProviderKind
{
    Imap = 0,
    Pop3 = 1,
    Gmail = 2,
    Microsoft = 3,
    Yahoo = 4,
    ICloud = 5,
    ProtonBridge = 6,
    Aol = 7,
    Zoho = 8,
    Fastmail = 9,
    Gmx = 10,
    Yandex = 11,
    MailCom = 12,
    /// <summary>Mail Thunderbird keeps on this PC, for accounts MailArch cannot reach directly.</summary>
    Thunderbird = 13,
    /// <summary>MBOX files, Maildir folders or .eml files on disk.</summary>
    LocalFolder = 14,
    /// <summary>Mail forwarded to an address at your own domain, collected from a Cloudflare Email Worker.</summary>
    ForwardReceiver = 15,
}

/// <summary>What to do with a forwarded message that carries other emails as attachments.</summary>
/// <summary>What to do with mail that came through no mailbox in <see cref="ReceiverOptions.Sources"/>.</summary>
public enum UnwrapMode
{
    /// <summary>Unwrap only when an Outlook inbox rule stamped the wrapper as made by its own mailbox.</summary>
    Automatic = 0,
    /// <summary>Always keep exactly what arrived.</summary>
    Never = 1,
    /// <summary>Always archive attached emails as messages of their own.</summary>
    Always = 2,
}

/// <summary>How one mailbox forwards to the receiver, which decides whether attached emails are unwrapped.</summary>
public enum ForwardStyle
{
    /// <summary>Decide per message: unwrap a wrapper the mailbox made that carries only emails; keep everything else.</summary>
    Auto = 0,
    /// <summary>The mailbox forwards as attachment: unwrap every wrapper it made, keeping the wrapper too if it has other files.</summary>
    AsAttachment = 1,
    /// <summary>The mailbox forwards or redirects the original: keep exactly what arrives, attached emails and all.</summary>
    AsIs = 2,
}

/// <summary>One of your mailboxes that forwards to a receiver address.</summary>
public sealed class ForwardSource
{
    public string Address { get; set; } = "";
    /// <summary>Shown as the folder name; the address when empty.</summary>
    public string Name { get; set; } = "";
    public ForwardStyle Style { get; set; }
    public string DisplayName => Name.Trim().Length > 0 ? Name.Trim() : Address;
}

/// <summary>Settings for <see cref="ProviderKind.ForwardReceiver"/> accounts. One account per receiving address;
/// any number of mailboxes can forward to it, each handled its own way.</summary>
public sealed class ReceiverOptions
{
    /// <summary>The mailboxes forwarding to this address. MailArch recognises each message's mailbox from the
    /// headers the forwarding service adds, and handles it by that mailbox's <see cref="ForwardStyle"/>.</summary>
    public List<ForwardSource> Sources { get; set; } = new();
    /// <summary>Older settings: addresses only. Read as <see cref="Sources"/> with the style <see cref="Unwrap"/> implies.</summary>
    public List<string> ForwardedFrom { get; set; } = new();
    /// <summary>Mail from no listed mailbox.</summary>
    public UnwrapMode Unwrap { get; set; } = UnwrapMode.Automatic;
    /// <summary>File each mailbox's mail in a folder of its own (mail from no listed mailbox goes to Inbox).</summary>
    public bool FolderPerSource { get; set; } = true;
    /// <summary>Add a mailbox to <see cref="Sources"/> the first time mail arrives through it.</summary>
    public bool AddNewSources { get; set; } = true;
    /// <summary>Leave messages on Cloudflare after archiving them (by default they are deleted there once archived).</summary>
    public bool KeepOnReceiver { get; set; }

    /// <summary><see cref="Sources"/> plus any older address-only entries.</summary>
    public List<ForwardSource> AllSources()
    {
        var all = Sources.Where(x => x.Address.Trim().Length > 0).ToList();
        var legacy = Unwrap switch { UnwrapMode.Never => ForwardStyle.AsIs, UnwrapMode.Always => ForwardStyle.AsAttachment, _ => ForwardStyle.Auto };
        foreach (var a in ForwardedFrom.Select(x => x.Trim()).Where(x => x.Length > 0))
            if (!all.Any(x => string.Equals(x.Address.Trim(), a, StringComparison.OrdinalIgnoreCase)))
                all.Add(new ForwardSource { Address = a.ToLowerInvariant(), Style = legacy });
        return all;
    }
}

public static class ProviderKindExtensions
{
    /// <summary>True for sources read from disk rather than a mail server.</summary>
    public static bool IsLocal(this ProviderKind k) => k is ProviderKind.Thunderbird or ProviderKind.LocalFolder;
}

/// <summary>Settings for accounts read from disk (<see cref="ProviderKind.IsLocal"/>).</summary>
public sealed class LocalSourceOptions
{
    /// <summary>The mail folder to read: a Thunderbird account's folder, an MBOX file, or a folder of mail.</summary>
    public string Path { get; set; } = "";
    /// <summary>Thunderbird profile folder (Thunderbird only).</summary>
    public string? ProfilePath { get; set; }
    /// <summary>Thunderbird's key for the account's server, e.g. "server2" (Thunderbird only).</summary>
    public string? ServerKey { get; set; }
    /// <summary>Start Thunderbird before a backup if it is not running.</summary>
    public bool StartApp { get; set; } = true;
    /// <summary>Close and reopen Thunderbird before a backup so it checks every folder now.</summary>
    public bool RestartToSync { get; set; }
    /// <summary>Keep Thunderbird set to download every message of every folder.</summary>
    public bool ManageSettings { get; set; } = true;
    /// <summary>Longest wait for Thunderbird to finish downloading before the backup reads its files.</summary>
    public int WaitMinutes { get; set; } = 10;
}

public enum AuthKind
{
    Password = 0,     // normal or app password
    OAuthGoogle = 1,
    OAuthMicrosoft = 2,
}

public enum Security
{
    SslOnConnect = 0,
    StartTls = 1,
    None = 2,          // only allowed for localhost (Proton Bridge)
}

public enum CompressionLevel
{
    Fast = 3,
    Balanced = 12,
    Maximum = 19,
}

/// <summary>Special role a folder plays; drives icons and sort order in the viewer.</summary>
public enum FolderRole
{
    None = 0, Inbox, Sent, Drafts, Junk, Trash, Archive, All, Flagged, Important, Label
}

public sealed class Account
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public ProviderKind Provider { get; set; }
    public AuthKind Auth { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public Security Security { get; set; }
    public string UserName { get; set; } = "";
    /// <summary>Password, app password or OAuth refresh token, encrypted by an <see cref="ISecretProtector"/>.</summary>
    public byte[]? ProtectedSecret { get; set; }
    /// <summary>OAuth client id (and secret for Google desktop apps) the user registered.</summary>
    public string? OAuthClientId { get; set; }
    public string? OAuthClientSecret { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Folder names (full paths) to skip. Empty means everything.</summary>
    public List<string> ExcludedFolders { get; set; } = new();
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset? LastSuccess { get; set; }
    /// <summary>Only for local sources (Thunderbird, MBOX or mail folders).</summary>
    public LocalSourceOptions? Local { get; set; }
    /// <summary>Only for <see cref="ProviderKind.ForwardReceiver"/>. Host holds the receiver's URL and the secret its token.</summary>
    public ReceiverOptions? Receiver { get; set; }
}

public sealed class Folder
{
    public long Id { get; set; }
    public long AccountId { get; set; }
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public FolderRole Role { get; set; }
    public long UidValidity { get; set; }
    public long UidNext { get; set; }
    public long HighestModSeq { get; set; }
    public int MessageCount { get; set; }
    public DateTimeOffset? LastSync { get; set; }
}

[Flags]
public enum MailFlags
{
    None = 0, Seen = 1, Answered = 2, Flagged = 4, Deleted = 8, Draft = 16, Recent = 32, Forwarded = 64,
}

/// <summary>One stored message (unique per account by content hash).</summary>
public sealed class MessageSummary
{
    public long Id { get; set; }
    public long AccountId { get; set; }
    public string Subject { get; set; } = "";
    public string FromName { get; set; } = "";
    public string FromAddress { get; set; } = "";
    public string To { get; set; } = "";
    public DateTimeOffset Date { get; set; }
    public long Size { get; set; }
    public long StoredSize { get; set; }
    public int AttachmentCount { get; set; }
    public string Snippet { get; set; } = "";
    public MailFlags Flags { get; set; }
    public bool DeletedOnServer { get; set; }
    /// <summary>The email and every picture and linked page it uses are saved (not only the email itself).</summary>
    public bool FullyArchived { get; set; }
    public string? MessageIdHeader { get; set; }
    public DateTimeOffset ArchivedAt { get; set; }
}

public sealed class AttachmentInfo
{
    public long MessageId { get; set; }
    public int Index { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public bool IsInline { get; set; }
    public string? ContentId { get; set; }
}

public enum RunStatus { Running = 0, Done = 1, Warning = 2, Failed = 3, Cancelled = 4 }

public enum RunTrigger { Scheduled = 0, Manual = 1, Startup = 2 }

public sealed class BackupRun
{
    public long Id { get; set; }
    public DateTimeOffset Started { get; set; }
    public DateTimeOffset? Finished { get; set; }
    public RunTrigger Trigger { get; set; }
    public RunStatus Status { get; set; }
    public long NewMessages { get; set; }
    public long UpdatedMessages { get; set; }
    public long DeletedOnServer { get; set; }
    public int Errors { get; set; }
    public long BytesDownloaded { get; set; }
    public long BytesWritten { get; set; }
    public string Log { get; set; } = "";
}

public sealed class ArchiveStats
{
    public long Messages { get; set; }
    /// <summary>Every copy counted: what the mailboxes hold (a message in three folders counts three times).</summary>
    public long OriginalBytes { get; set; }
    /// <summary>Each message counted once.</summary>
    public long UniqueBytes { get; set; }
    public long StoredBytes { get; set; }
    public long Duplicates { get; set; }
    public long Attachments { get; set; }
    public long UniqueAttachments { get; set; }
    public double Ratio => StoredBytes == 0 ? 0 : (double)OriginalBytes / StoredBytes;
    /// <summary>How much smaller the archive is than one copy of each message: the compression alone.</summary>
    public double CompressionRatio => StoredBytes == 0 ? 0 : (double)UniqueBytes / StoredBytes;
}

/// <summary>Encrypts secrets at rest. On Windows this is DPAPI (current user).</summary>
public interface ISecretProtector
{
    byte[] Protect(string secret);
    string Unprotect(byte[] data);
}
