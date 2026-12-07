using System.IO.Compression;
using System.Text;
using MailArch.Core.Storage;
using MimeKit;

namespace MailArch.Core.Export;

public enum ExportFormat { EmlFiles, Mbox, Zip, AttachmentsOnly }

/// <summary>Exports archived mail in standard formats any mail program can open.</summary>
public sealed class Exporter(MailArchive archive)
{
    public static string FileNameFor(MessageSummary m)
    {
        var subject = string.IsNullOrWhiteSpace(m.Subject) ? "(no subject)" : m.Subject;
        return Safe($"{m.Date.LocalDateTime:yyyy-MM-dd HHmm} - {Truncate(subject, 80)}") + ".eml";
    }

    /// <summary>Saves one message as an .eml file, byte for byte as the server sent it.</summary>
    public void SaveEml(long messageId, string path) => File.WriteAllBytes(path, archive.GetRawMessage(messageId));

    public async Task<int> ExportAsync(IReadOnlyList<MessageSummary> messages, ExportFormat format, string target,
        IProgress<(int done, int total)>? progress = null, CancellationToken ct = default)
    {
        return format switch
        {
            ExportFormat.EmlFiles => await Task.Run(() => ExportEml(messages, target, progress, ct), ct),
            ExportFormat.Mbox => await Task.Run(() => ExportMbox(messages, target, progress, ct), ct),
            ExportFormat.Zip => await Task.Run(() => ExportZip(messages, target, progress, ct), ct),
            ExportFormat.AttachmentsOnly => await Task.Run(() => ExportAttachments(messages, target, progress, ct), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
    }

    public int ExportEml(IReadOnlyList<MessageSummary> messages, string dir, IProgress<(int, int)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < messages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var name = Unique(used, FileNameFor(messages[i]));
            File.WriteAllBytes(Path.Combine(dir, name), archive.GetRawMessage(messages[i].Id));
            progress?.Report((i + 1, messages.Count));
        }
        return messages.Count;
    }

    /// <summary>mboxrd: "From " lines inside messages are quoted with '>' so they round-trip.</summary>
    public int ExportMbox(IReadOnlyList<MessageSummary> messages, string path, IProgress<(int, int)>? progress, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        for (var i = 0; i < messages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var m = messages[i];
            var sender = string.IsNullOrEmpty(m.FromAddress) ? "MAILER-DAEMON" : m.FromAddress.Replace(' ', '_');
            var header = $"From {sender} {m.Date.UtcDateTime:ddd MMM d HH:mm:ss yyyy}\n";
            fs.Write(Encoding.ASCII.GetBytes(header));
            WriteMboxrdBody(fs, archive.GetRawMessage(m.Id));
            fs.WriteByte((byte)'\n');
            progress?.Report((i + 1, messages.Count));
        }
        return messages.Count;
    }

    private static void WriteMboxrdBody(Stream output, byte[] raw)
    {
        var lineStart = 0;
        for (var i = 0; i <= raw.Length; i++)
        {
            if (i < raw.Length && raw[i] != '\n') continue;
            var end = i < raw.Length ? i + 1 : raw.Length;
            var line = raw.AsSpan(lineStart, end - lineStart);
            var j = 0;
            while (j < line.Length && line[j] == '>') j++;
            if (line.Length - j >= 5 && line.Slice(j, 5).SequenceEqual("From "u8))
                output.WriteByte((byte)'>');
            // mbox uses LF line endings.
            if (line.Length >= 2 && line[^2] == '\r' && line[^1] == '\n')
            {
                output.Write(line[..^2]);
                output.WriteByte((byte)'\n');
            }
            else output.Write(line);
            lineStart = end;
        }
        if (raw.Length > 0 && raw[^1] != '\n') output.WriteByte((byte)'\n');
    }

    public int ExportZip(IReadOnlyList<MessageSummary> messages, string path, IProgress<(int, int)>? progress, CancellationToken ct)
    {
        var accounts = archive.GetAccounts().ToDictionary(a => a.Id, a => Safe(a.Name));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < messages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var m = messages[i];
            var folder = accounts.GetValueOrDefault(m.AccountId, "Account");
            var name = Unique(used, folder + "/" + FileNameFor(m));
            var entry = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal);
            entry.LastWriteTime = m.Date;
            using (var s = entry.Open())
                s.Write(archive.GetRawMessage(m.Id));
            progress?.Report((i + 1, messages.Count));
        }
        return messages.Count;
    }

    /// <summary>Saves the attachments (not inline images) of each message into one folder.</summary>
    public int ExportAttachments(IReadOnlyList<MessageSummary> messages, string dir, IProgress<(int, int)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (messages[i].AttachmentCount > 0)
            {
                var msg = Load(messages[i].Id);
                foreach (var part in MimeSplitter.AttachmentParts(msg).Where(p => p.IsAttachment))
                {
                    var name = Unique(used, Safe(part.FileName ?? "attachment"));
                    using var fs = File.Create(Path.Combine(dir, name));
                    part.Content?.DecodeTo(fs);
                    count++;
                }
            }
            progress?.Report((i + 1, messages.Count));
        }
        return count;
    }

    /// <summary>Saves one attachment, by the index the archive lists it under.</summary>
    public void SaveAttachment(long messageId, int index, string path)
    {
        var part = MimeSplitter.AttachmentParts(Load(messageId)).ElementAtOrDefault(index)
                   ?? throw new KeyNotFoundException("That attachment is not in the message.");
        using var fs = File.Create(path);
        part.Content?.DecodeTo(fs);
    }

    public byte[] GetAttachmentBytes(long messageId, int index)
    {
        var part = MimeSplitter.AttachmentParts(Load(messageId)).ElementAtOrDefault(index)
                   ?? throw new KeyNotFoundException("That attachment is not in the message.");
        using var ms = new MemoryStream();
        part.Content?.DecodeTo(ms);
        return ms.ToArray();
    }

    public MimeMessage Load(long messageId) => MimeMessage.Load(new MemoryStream(archive.GetRawMessage(messageId)));

    public static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(bad.Contains(c) || char.IsControl(c) ? '_' : c);
        var s = sb.ToString().Trim().TrimEnd('.');
        return s.Length == 0 ? "_" : s;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd();

    private static string Unique(HashSet<string> used, string name)
    {
        if (used.Add(name)) return name;
        var ext = Path.GetExtension(name);
        var stem = name[..^ext.Length];
        for (var n = 2; ; n++)
        {
            var candidate = $"{stem} ({n}){ext}";
            if (used.Add(candidate)) return candidate;
        }
    }
}
