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
    public long OriginalBytes { get; set; }
    public long StoredBytes { get; set; }
    public long Duplicates { get; set; }
    public long Attachments { get; set; }
    public long UniqueAttachments { get; set; }
    public double Ratio => StoredBytes == 0 ? 0 : (double)OriginalBytes / StoredBytes;
}

/// <summary>Encrypts secrets at rest. On Windows this is DPAPI (current user).</summary>
public interface ISecretProtector
{
    byte[] Protect(string secret);
    string Unprotect(byte[] data);
}
