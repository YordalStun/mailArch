using System.Text.Json;
using System.Text.RegularExpressions;

namespace MailArch.Core.Web;

public sealed class WebImportLimits
{
    public static readonly WebImportLimits Default = new();
    public long MaxPageBytes { get; init; } = 10L * 1024 * 1024;
    public long MaxImageBytes { get; init; } = 5L * 1024 * 1024;
    public long MaxShotBytes { get; init; } = 3L * 1024 * 1024;
    public long MaxMetaBytes { get; init; } = 16 * 1024;
    public long MaxStatusBytes { get; init; } = 64 * 1024;
    public long MaxLogBytes { get; init; } = 1024 * 1024;
    public long MaxTotalBytes { get; init; } = 16L * 1024 * 1024 * 1024; // per run; items are read one at a time
}

/// <summary>One thing to fetch, as the app sent it.</summary>
public sealed record CaptureItem(int N, long WebId, string Url, WebKind Kind);

/// <summary>What the app keeps for one item after every check.</summary>
public sealed class ImportedItem
{
    public required CaptureItem Item { get; init; }
    public bool Ok { get; init; }
    /// <summary>The picture (as sent, proven to be one) or the cleaned page.</summary>
    public byte[]? Content { get; init; }
    public string? ContentType { get; init; }
    public string? Title { get; init; }
    public byte[]? Shot { get; init; }
    public string? FinalUrl { get; init; }
    public string? Error { get; init; }
    public bool Permanent { get; init; }
}

public sealed class ImportReport
{
    public List<ImportedItem> Items { get; } = [];
    /// <summary>Items with no result at all (the run stopped early): left in the queue untouched.</summary>
    public List<CaptureItem> Missing { get; } = [];
    /// <summary>Files that were refused, and why. Never read.</summary>
    public List<string> Rejected { get; } = [];
    public CaptureDone? Done { get; set; }
    public int OkCount { get; set; }
    public int FailedCount { get; set; }
    /// <summary>The capture tool's log, as plain text with control characters removed (null if there was none).</summary>
    public string? Log { get; set; }
}

/// <summary>
/// Reads what the capture tool left in its results folder, treating every byte as hostile.
///  1. The folder: only plain files with expected names for items we asked for; no subfolders,
///     links or extra files; sizes are checked before anything is read, and reads stop at the limit.
///  2. Status files: small, strictly-shaped JSON; unknown fields refuse the file; text is cleaned.
///     The address saved is always the one we asked for, never one the tool reports.
///  3. Pictures: kept only if their bytes are PNG, JPEG, GIF or WebP of a sane size (never SVG);
///     the type is taken from the bytes. Nothing is decoded here.
///  4. Pages: rebuilt by <see cref="PageCleaner"/> into one inert HTML file.
/// The folder is emptied afterwards.
/// </summary>
public static partial class WebImport
{
    /// <param name="accept">Called once the final report is read, before any item: false leaves every item unread (as missing).</param>
    /// <param name="onItem">If given, each item is handed over as soon as it is checked instead of being kept in the report, so a large batch is never all in memory.</param>
    public static ImportReport Import(string outDir, IReadOnlyList<CaptureItem> job, WebImportLimits? limits = null,
        Func<CaptureDone?, bool>? accept = null, Action<ImportedItem>? onItem = null)
    {
        limits ??= WebImportLimits.Default;
        var report = new ImportReport();
        var byN = job.ToDictionary(j => j.N);
        var files = new Dictionary<(int n, string ext), FileInfo>();
        FileInfo? done = null;

        var dir = new DirectoryInfo(outDir);
        if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || dir.LinkTarget != null)
        {
            report.Rejected.Add("results folder missing or not a real folder");
            report.Missing.AddRange(job);
            return report;
        }

        var maxEntries = job.Count * 3 + 2;
        var seen = 0;
        long total = 0;
        foreach (var e in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = true }))
        {
            if (++seen > maxEntries + 50)
            {
                report.Rejected.Add("too many files; the rest were not looked at");
                break;
            }
            var name = e.Name;
            if (e is DirectoryInfo) { report.Rejected.Add($"{Show(name)}: folder"); continue; }
            if (e.Attributes.HasFlag(FileAttributes.ReparsePoint) || e.LinkTarget != null) { report.Rejected.Add($"{Show(name)}: link"); continue; }
            var f = (FileInfo)e;
            if (name == CaptureProtocol.DoneFile) { done = f; continue; }
            if (name == CaptureProtocol.ProgressFile) continue;
            if (name == CaptureProtocol.LogFile)
            {
                report.Log = ReadCapped(f, limits.MaxLogBytes) is { } logBytes ? PlainText(logBytes) : "(the log was too big to read)";
                continue;
            }
            var m = ResultName().Match(name);
            if (!m.Success) { report.Rejected.Add($"{Show(name)}: unexpected file"); continue; }
            var n = int.Parse(m.Groups[1].Value);
            var ext = m.Groups[2].Value;
            if (!byN.TryGetValue(n, out var item)) { report.Rejected.Add($"{name}: not asked for"); continue; }
            if (ext == "shot" && item.Kind != WebKind.Page) { report.Rejected.Add($"{name}: not expected"); continue; }
            var cap = ext switch
            {
                "meta" => limits.MaxMetaBytes,
                "shot" => limits.MaxShotBytes,
                _ => item.Kind == WebKind.Image ? limits.MaxImageBytes : limits.MaxPageBytes,
            };
            if (f.Length > cap) { report.Rejected.Add($"{name}: too big ({f.Length:N0} bytes)"); continue; }
            if ((total += f.Length) > limits.MaxTotalBytes) { report.Rejected.Add($"{name}: over the total limit"); continue; }
            files[(n, ext)] = f;
        }

        if (done != null)
            report.Done = ReadJson<CaptureDone>(done, limits.MaxStatusBytes, report.Rejected) is { } d ? CleanDone(d) : null;

        if (accept != null && !accept(report.Done))
        {
            report.Missing.AddRange(job);
            return report;
        }
        void Add(ImportedItem i)
        {
            if (i.Ok) report.OkCount++; else report.FailedCount++;
            if (onItem != null) onItem(i); else report.Items.Add(i);
        }

        foreach (var item in job)
        {
            if (!files.TryGetValue((item.N, "meta"), out var metaFile)) { report.Missing.Add(item); continue; }
            var meta = ReadJson<CaptureMeta>(metaFile, limits.MaxMetaBytes, report.Rejected);
            if (meta == null) { Add(Fail(item, "the capture tool's report was unreadable", false)); continue; }
            if (!meta.Ok)
            {
                Add(Fail(item, PageCleaner.Text(meta.Error, 200) ?? $"not saved (HTTP {Math.Clamp(meta.Status, 0, 999)})", meta.Permanent));
                continue;
            }
            if (!files.TryGetValue((item.N, "body"), out var bodyFile)) { Add(Fail(item, "nothing was saved", false)); continue; }
            var body = ReadCapped(bodyFile, item.Kind == WebKind.Image ? limits.MaxImageBytes : limits.MaxPageBytes);
            if (body == null) { Add(Fail(item, "could not be read", false)); continue; }
            var finalUrl = WebLinks.Normalize(meta.FinalUrl);

            if (item.Kind == WebKind.Image)
            {
                var img = Sniff.Image(body);
                Add(img == null
                    ? Fail(item, "not a picture that can be kept safely", true)
                    : new ImportedItem { Item = item, Ok = true, Content = body, ContentType = img.Value.mime, FinalUrl = finalUrl });
                continue;
            }

            var isHtml = string.Equals(meta.Type, "text/html", StringComparison.OrdinalIgnoreCase);
            PageCleaner.Result? page;
            try { page = isHtml ? PageCleaner.FromHtml(body, item.Url) : PageCleaner.FromMhtml(body, item.Url); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { page = null; } // a parser choked: keep nothing
            if (page == null) { Add(Fail(item, "the page could not be cleaned", false)); continue; }

            byte[]? shot = null;
            if (files.TryGetValue((item.N, "shot"), out var shotFile) && ReadCapped(shotFile, limits.MaxShotBytes) is { } s
                && Sniff.Image(s)?.mime is "image/jpeg" or "image/png")
                shot = s;

            Add(new ImportedItem
            {
                Item = item, Ok = true, Content = System.Text.Encoding.UTF8.GetBytes(page.Html), ContentType = "text/html",
                Title = PageCleaner.Text(meta.Title) ?? page.Title, Shot = shot, FinalUrl = finalUrl,
            });
        }
        return report;
    }

    /// <summary>Reads the capture tool's progress while it runs. Null if missing or not trustworthy.</summary>
    public static CaptureProgress? ReadProgress(string outDir)
    {
        var f = new FileInfo(Path.Combine(outDir, CaptureProtocol.ProgressFile));
        if (!f.Exists || f.Attributes.HasFlag(FileAttributes.ReparsePoint) || f.LinkTarget != null || f.Length > 4096) return null;
        try
        {
            var p = ReadJson<CaptureProgress>(f, 4096, []);
            if (p == null) return null;
            p.Total = Math.Clamp(p.Total, 0, 100_000);
            p.Done = Math.Clamp(p.Done, 0, p.Total);
            p.Stage = PageCleaner.Text(p.Stage, 120);
            return p;
        }
        catch (IOException) { return null; } // being written
    }

    /// <summary>Removes everything from the results folder (without following links).</summary>
    public static void Clear(string outDir)
    {
        var dir = new DirectoryInfo(outDir);
        if (!dir.Exists || dir.LinkTarget != null) return;
        foreach (var e in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }))
        {
            try
            {
                if (e is DirectoryInfo d && d.LinkTarget == null && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) d.Delete(true);
                else e.Delete(); // a link is removed itself; what it points to is left alone
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Text only: UTF-8, control characters (other than line breaks and tabs) and direction overrides removed.</summary>
    public static string PlainText(byte[] bytes)
    {
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\n' or '\t') sb.Append(c);
            else if (c == '\r') continue;
            else if (char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') sb.Append('?');
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static ImportedItem Fail(CaptureItem item, string error, bool permanent) =>
        new() { Item = item, Ok = false, Error = error, Permanent = permanent };

    private static CaptureDone CleanDone(CaptureDone d)
    {
        d.Error = PageCleaner.Text(d.Error, 300);
        d.Checks = d.Checks?.Take(20).Select(c => PageCleaner.Text(c, 200)).OfType<string>().ToList();
        return d;
    }

    private static T? ReadJson<T>(FileInfo f, long cap, List<string> rejected) where T : class
    {
        var bytes = ReadCapped(f, cap);
        if (bytes == null) { rejected.Add($"{f.Name}: too big or unreadable"); return null; }
        try { return JsonSerializer.Deserialize<T>(bytes, CaptureProtocol.Json); }
        catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException)
        {
            rejected.Add($"{f.Name}: not in the expected shape");
            return null;
        }
    }

    /// <summary>Reads at most <paramref name="cap"/> bytes; a file longer than that (even one that grew) is refused.</summary>
    private static byte[]? ReadCapped(FileInfo f, long cap)
    {
        try
        {
            using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            var buf = new byte[Math.Min(cap + 1, Math.Max(0, s.Length) + 1)];
            var read = 0;
            while (read < buf.Length)
            {
                var r = s.Read(buf, read, buf.Length - read);
                if (r == 0) break;
                read += r;
            }
            if (read > cap) return null;
            if (s.ReadByte() != -1) return null;
            return buf[..read];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Show(string name) => PageCleaner.Text(name, 60) ?? "?";

    [GeneratedRegex(@"^(\d{1,5})\.(meta|body|shot)$", RegexOptions.CultureInvariant)]
    private static partial Regex ResultName();
}
