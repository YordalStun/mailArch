using System.Globalization;
using System.Text;
using MailArch.Core;

namespace MailArch.Sync.Local;

public enum LocalFolderKind { Mbox, Maildir, Eml }

/// <summary>A folder of mail on disk: one MBOX file, one Maildir, or a directory of .eml files.</summary>
public sealed record LocalFolder(string Path, string Name, FolderRole Role, LocalFolderKind Kind, string FullPath)
{
    /// <summary>Changes whenever the folder's files change; lets unchanged folders be skipped.</summary>
    public (long size, long ticks) Signature() => LocalStore.Signature(this);
}

/// <summary>One message read from disk, with Thunderbird's own bookkeeping headers removed.</summary>
public sealed class LocalMessage
{
    public required byte[] Raw { get; init; }
    public MailFlags Flags { get; init; }
    /// <summary>Thunderbird deleted it but has not compacted the folder yet.</summary>
    public bool Expunged { get; init; }
    /// <summary>Thunderbird only has part of it (headers or some attachments).</summary>
    public bool Partial { get; init; }
    /// <summary>Last message of an MBOX file (may still be being written).</summary>
    public bool IsLastInFile { get; set; }
}

/// <summary>
/// Finds and reads mail stored on disk: Thunderbird's folders (MBOX or Maildir, with ".sbd"
/// subfolder directories), other MBOX files, Maildir folders, and .eml files.
/// </summary>
public static class LocalStore
{
    private static readonly HashSet<string> NotMail = new(StringComparer.OrdinalIgnoreCase)
    {
        ".msf", ".dat", ".html", ".htm", ".json", ".sqlite", ".sqlite-wal", ".sqlite-shm", ".js", ".ini", ".lock",
        ".log", ".bak", ".txt", ".xml", ".db", ".tmp", ".mozlz4", ".lz4", ".css", ".png", ".jpg", ".gif", ".ico",
    };

    // ───────────────────────── finding folders ─────────────────────────

    /// <summary>All mail folders under <paramref name="root"/> (a directory, or a single MBOX/.eml file).</summary>
    public static List<LocalFolder> FindFolders(string root)
    {
        var list = new List<LocalFolder>();
        if (File.Exists(root))
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(root);
            var kind = root.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) ? LocalFolderKind.Eml : LocalFolderKind.Mbox;
            list.Add(new LocalFolder(name, name, RoleOf(name), kind, root));
            return list;
        }
        if (!Directory.Exists(root)) return list;
        if (IsMaildir(root))
        {
            var name = new DirectoryInfo(root).Name;
            list.Add(new LocalFolder("INBOX", "Inbox", FolderRole.Inbox, LocalFolderKind.Maildir, root));
        }
        Walk(root, "", list);
        return list.OrderBy(f => f.Role == FolderRole.Inbox ? 0 : f.Role == FolderRole.None ? 2 : 1)
                   .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void Walk(string dir, string prefix, List<LocalFolder> list)
    {
        IEnumerable<string> files, dirs;
        try
        {
            files = Directory.EnumerateFiles(dir).ToList();
            dirs = Directory.EnumerateDirectories(dir).ToList();
        }
        catch (UnauthorizedAccessException) { return; }

        var hasEml = false;
        foreach (var file in files)
        {
            var name = System.IO.Path.GetFileName(file);
            var ext = System.IO.Path.GetExtension(file);
            if (ext.Equals(".eml", StringComparison.OrdinalIgnoreCase)) { hasEml = true; continue; }
            if (NotMail.Contains(ext) || name.StartsWith('.')) continue;
            var hasSummary = File.Exists(file + ".msf");
            if (!hasSummary && !LooksLikeMbox(file)) continue;
            var display = ext.Equals(".mbox", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mbx", StringComparison.OrdinalIgnoreCase)
                ? System.IO.Path.GetFileNameWithoutExtension(file) : name;
            list.Add(new LocalFolder(Join(prefix, display), Pretty(display), RoleOf(display), LocalFolderKind.Mbox, file));
        }
        if (hasEml && prefix.Length > 0)
            list.Add(new LocalFolder(prefix, Pretty(Last(prefix)), RoleOf(Last(prefix)), LocalFolderKind.Eml, dir));
        else if (hasEml)
            list.Add(new LocalFolder("INBOX", "Inbox", FolderRole.Inbox, LocalFolderKind.Eml, dir));

        foreach (var sub in dirs)
        {
            var name = System.IO.Path.GetFileName(sub);
            if (name is "cur" or "new" or "tmp" && IsMaildir(dir)) continue;
            if (name.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase))
            {
                // Thunderbird keeps a folder's subfolders in "<folder>.sbd".
                Walk(sub, Join(prefix, name[..^4]), list);
                continue;
            }
            if (IsMaildir(sub))
            {
                list.Add(new LocalFolder(Join(prefix, name), Pretty(name), RoleOf(name), LocalFolderKind.Maildir, sub));
                continue;
            }
            Walk(sub, Join(prefix, name), list);
        }
    }

    private static string Join(string prefix, string name) => prefix.Length == 0 ? name : prefix + "/" + name;
    private static string Last(string path) => path[(path.LastIndexOf('/') + 1)..];
    private static string Pretty(string name) => name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "Inbox" : name;

    private static bool IsMaildir(string dir) => Directory.Exists(System.IO.Path.Combine(dir, "cur"));

    private static bool LooksLikeMbox(string file)
    {
        try
        {
            using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[5];
            return s.ReadAtLeast(head, 5, false) == 5 && head.SequenceEqual("From "u8);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static FolderRole RoleOf(string name) => name.ToLowerInvariant() switch
    {
        "inbox" => FolderRole.Inbox,
        "sent" or "sent items" or "sent mail" or "sent messages" or "gesendet" or "envoyés" => FolderRole.Sent,
        "drafts" or "draft" or "entwürfe" or "brouillons" => FolderRole.Drafts,
        "junk" or "spam" or "junk email" or "junk e-mail" or "bulk" or "bulk mail" => FolderRole.Junk,
        "trash" or "deleted" or "deleted items" or "deleted messages" or "bin" or "papierkorb" => FolderRole.Trash,
        "archive" or "archives" or "all mail" => FolderRole.Archive,
        _ => FolderRole.None,
    };

    internal static (long size, long ticks) Signature(LocalFolder f)
    {
        try
        {
            if (f.Kind == LocalFolderKind.Mbox)
            {
                var fi = new FileInfo(f.FullPath);
                return fi.Exists ? (fi.Length, fi.LastWriteTimeUtc.Ticks) : (-1, 0);
            }
            long size = 0, ticks = 0, count = 0;
            foreach (var file in MessageFiles(f))
            {
                var fi = new FileInfo(file);
                size += fi.Length;
                ticks = Math.Max(ticks, fi.LastWriteTimeUtc.Ticks);
                count++;
            }
            // Include the count so a deleted file changes the signature even when sizes match.
            return (size, ticks ^ count);
        }
        catch (IOException) { return (-1, 0); }
    }

    // ───────────────────────── reading messages ─────────────────────────

    /// <summary>Reads every message in a folder, oldest first for MBOX.</summary>
    public static IEnumerable<LocalMessage> Read(LocalFolder f, CancellationToken ct = default) => f.Kind switch
    {
        LocalFolderKind.Mbox => ReadMbox(f.FullPath, ct),
        _ => ReadFiles(f, ct),
    };

    private static IEnumerable<string> MessageFiles(LocalFolder f) => f.Kind switch
    {
        LocalFolderKind.Maildir => new[] { "cur", "new" }
            .Select(d => System.IO.Path.Combine(f.FullPath, d))
            .Where(Directory.Exists)
            .SelectMany(Directory.EnumerateFiles),
        LocalFolderKind.Eml when File.Exists(f.FullPath) => [f.FullPath],
        LocalFolderKind.Eml => Directory.EnumerateFiles(f.FullPath, "*.eml"),
        _ => [],
    };

    private static IEnumerable<LocalMessage> ReadFiles(LocalFolder f, CancellationToken ct)
    {
        foreach (var file in MessageFiles(f).OrderBy(x => x, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            byte[] data;
            try { data = File.ReadAllBytes(file); }
            catch (FileNotFoundException) { continue; } // moved or deleted while we were reading
            catch (DirectoryNotFoundException) { continue; }
            if (data.Length == 0) continue;
            var m = Clean(data, 0, data.Length, unescapeFrom: false);
            // Maildir flags in the file name (":2,FRS") for Maildirs not written by Thunderbird.
            if (f.Kind == LocalFolderKind.Maildir && !m.hadMozillaStatus)
            {
                var colon = file.LastIndexOf(":2,", StringComparison.Ordinal);
                var info = colon >= 0 ? file[(colon + 3)..] : "";
                var fl = MailFlags.None;
                if (info.Contains('S')) fl |= MailFlags.Seen;
                if (info.Contains('R')) fl |= MailFlags.Answered;
                if (info.Contains('F')) fl |= MailFlags.Flagged;
                if (info.Contains('D')) fl |= MailFlags.Draft;
                if (info.Contains('P')) fl |= MailFlags.Forwarded;
                yield return new LocalMessage { Raw = m.raw, Flags = fl, Expunged = info.Contains('T') };
            }
            else
                yield return new LocalMessage { Raw = m.raw, Flags = m.flags, Expunged = m.expunged, Partial = m.partial };
        }
    }

    /// <summary>
    /// Streams an MBOX file. Messages start at lines beginning "From ". Lines of the form
    /// ">From " / ">>From " are unescaped (mboxrd). Only the bytes present when reading began are read.
    /// </summary>
    public static IEnumerable<LocalMessage> ReadMbox(string path, CancellationToken ct = default)
    {
        FileStream fs;
        try { fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16); }
        catch (FileNotFoundException) { yield break; }
        using (fs)
        {
            var limit = fs.Length;
            var reader = new LineReader(fs, limit);
            var current = new MemoryStream();
            var inMessage = false;
            LocalMessage? pending = null;

            while (reader.Next(out var line))
            {
                if (line.StartsWith("From "u8))
                {
                    if (inMessage)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (pending != null) yield return pending;
                        pending = Finish(current);
                        current.SetLength(0);
                    }
                    inMessage = true;
                    continue;
                }
                if (!inMessage) continue; // junk before the first separator
                if (line.Length > 5 && line[0] == (byte)'>')
                {
                    var i = 0;
                    while (i < line.Length && line[i] == (byte)'>') i++;
                    if (line[i..].StartsWith("From "u8)) line = line[1..];
                }
                current.Write(line);
            }
            if (pending != null) yield return pending;
            if (inMessage && current.Length > 0)
            {
                var last = Finish(current);
                last.IsLastInFile = true;
                yield return last;
            }
        }
    }

    private static LocalMessage Finish(MemoryStream current)
    {
        var buf = current.GetBuffer();
        var len = (int)current.Length;
        // The writer adds one empty line after each message.
        // That line can be CRLF even when the message itself uses LF.
        if (len >= 3 && buf[len - 3] == '\n' && buf[len - 2] == '\r' && buf[len - 1] == '\n') len -= 2;
        else if (len >= 2 && buf[len - 2] == '\n' && buf[len - 1] == '\n') len -= 1;
        var m = Clean(buf, 0, len, unescapeFrom: false);
        return new LocalMessage { Raw = m.raw, Flags = m.flags, Expunged = m.expunged, Partial = m.partial };
    }

    // Thunderbird's message flags (nsMsgMessageFlags) as written in X-Mozilla-Status / Status2.
    private const int MozRead = 0x1, MozReplied = 0x2, MozMarked = 0x4, MozExpunged = 0x8, MozPartial = 0x400, MozForwarded = 0x1000;
    private const int MozImapDeleted = 0x200000;

    /// <summary>
    /// Removes the bookkeeping headers Thunderbird puts in front of each message
    /// (X-Mozilla-Status, X-Mozilla-Status2, X-Mozilla-Keys, X-Account-Key, X-UIDL) and reads its flags.
    /// </summary>
    internal static (byte[] raw, MailFlags flags, bool expunged, bool partial, bool hadMozillaStatus) Clean(byte[] buf, int start, int len, bool unescapeFrom)
    {
        var pos = start;
        var end = start + len;
        int status = 0, status2 = 0;
        var had = false;
        while (pos < end)
        {
            var nl = Array.IndexOf(buf, (byte)'\n', pos, end - pos);
            var lineEnd = nl < 0 ? end : nl + 1;
            var line = buf.AsSpan(pos, lineEnd - pos);
            if (StartsWithIgnoreCase(line, "X-Mozilla-Status2:"))
            {
                status2 = ParseHex(line["X-Mozilla-Status2:".Length..]);
                had = true;
            }
            else if (StartsWithIgnoreCase(line, "X-Mozilla-Status:"))
            {
                status = ParseHex(line["X-Mozilla-Status:".Length..]);
                had = true;
            }
            else if (!StartsWithIgnoreCase(line, "X-Mozilla-Keys:") && !StartsWithIgnoreCase(line, "X-Account-Key:")
                     && !(had && StartsWithIgnoreCase(line, "X-UIDL:")))
                break;
            pos = lineEnd;
        }

        var flags = MailFlags.None;
        if ((status & MozRead) != 0) flags |= MailFlags.Seen;
        if ((status & MozReplied) != 0) flags |= MailFlags.Answered;
        if ((status & MozMarked) != 0) flags |= MailFlags.Flagged;
        if ((status & MozForwarded) != 0) flags |= MailFlags.Forwarded;
        if ((status2 & MozImapDeleted) != 0) flags |= MailFlags.Deleted;
        return (buf.AsSpan(pos, end - pos).ToArray(), flags, (status & MozExpunged) != 0, (status & MozPartial) != 0, had);
    }

    private static bool StartsWithIgnoreCase(ReadOnlySpan<byte> line, string prefix)
    {
        if (line.Length < prefix.Length) return false;
        for (var i = 0; i < prefix.Length; i++)
            if (char.ToLowerInvariant((char)line[i]) != char.ToLowerInvariant(prefix[i])) return false;
        return true;
    }

    private static int ParseHex(ReadOnlySpan<byte> value)
    {
        var s = Encoding.ASCII.GetString(value).Trim();
        return int.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    /// <summary>Reads lines (with their line endings) from a stream, up to a byte limit.</summary>
    private sealed class LineReader(Stream s, long limit)
    {
        private readonly byte[] _buf = new byte[1 << 16];
        private int _start, _end;
        private long _read;
        private byte[] _line = new byte[1024];

        public bool Next(out ReadOnlySpan<byte> line)
        {
            var len = 0;
            while (true)
            {
                if (_start == _end)
                {
                    var want = (int)Math.Min(_buf.Length, limit - _read);
                    var n = want <= 0 ? 0 : s.Read(_buf, 0, want);
                    _read += n;
                    _start = 0;
                    _end = n;
                    if (n == 0)
                    {
                        line = _line.AsSpan(0, len);
                        return len > 0;
                    }
                }
                var nl = Array.IndexOf(_buf, (byte)'\n', _start, _end - _start);
                var take = (nl < 0 ? _end : nl + 1) - _start;
                if (_line.Length < len + take) Array.Resize(ref _line, Math.Max(_line.Length * 2, len + take));
                Buffer.BlockCopy(_buf, _start, _line, len, take);
                len += take;
                _start += take;
                if (nl >= 0)
                {
                    line = _line.AsSpan(0, len);
                    return true;
                }
            }
        }
    }
}
