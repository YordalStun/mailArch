using System.Security.Cryptography;
using MailArch.Core.Web;
using MimeKit;

namespace MailArch.Core.Storage;

public enum WebStatus { Waiting = 0, Saved = 1, Failed = 2, Skipped = 3 }

/// <summary>A web address saved (or waiting to be saved) with the emails that use it.</summary>
public sealed class WebEntry
{
    public long Id { get; init; }
    public string Url { get; init; } = "";
    public WebKind Kind { get; init; }
    public WebStatus Status { get; init; }
    public DateTimeOffset? Captured { get; init; }
    public string? Title { get; init; }
    public string? ContentType { get; init; }
    public byte[]? BlobHash { get; init; }
    public byte[]? ShotHash { get; init; }
    public long Size { get; init; }
    public string? Note { get; init; }
    public int Attempts { get; init; }
}

public sealed class WebRules
{
    /// <summary>Links are saved once the email is this old, when one-time links have usually expired.</summary>
    public TimeSpan LinkDelay { get; init; } = TimeSpan.FromDays(2);
    /// <summary>Links in older mail are not saved (most are gone, and there are many).</summary>
    public TimeSpan LinkBackfill { get; init; } = TimeSpan.FromDays(365);
    /// <summary>Stop saving pages once saved web content uses this much (images are small and keep going).</summary>
    public long PageBudgetBytes { get; init; } = 20L * 1024 * 1024 * 1024;
}

public sealed class WebStats
{
    public long Waiting { get; set; }
    public long SavedImages { get; set; }
    public long SavedPages { get; set; }
    public long Failed { get; set; }
    public long Bytes { get; set; }
    public long Unscanned { get; set; }
}

/// <summary>Web content saved with emails: what to fetch, and what was fetched.</summary>
public sealed partial class MailArchive
{
    public const int WebMaxAttempts = 3;

    /// <summary>
    /// Looks through emails not yet looked at (newest first) for images and links worth saving,
    /// and queues them. Mail only in Spam/Junk is skipped. Returns how many emails were looked at.
    /// </summary>
    public int ScanForWeb(int max, WebRules rules, DateTimeOffset now, CancellationToken ct = default)
    {
        Checkpoint(); // the reader only sees committed mail
        var batch = new List<(long id, long date, bool junkOnly)>();
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, $"""
                SELECT m.id, m.date,
                       NOT EXISTS(SELECT 1 FROM locations l JOIN folders f ON f.id=l.folder_id WHERE l.message_id=m.id AND f.role<>{(int)FolderRole.Junk})
                FROM messages m WHERE m.web_scan IS NULL ORDER BY m.id DESC LIMIT $n
                """, ("$n", max)).ExecuteReader();
            while (r.Read()) batch.Add((r.GetInt64(0), r.GetInt64(1), r.GetInt64(2) != 0));
        }
        foreach (var (id, date, junkOnly) in batch)
        {
            ct.ThrowIfCancellationRequested();
            List<WebRef> refs = [];
            if (!junkOnly)
            {
                try { refs = WebLinks.Find(MimeMessage.Load(new MemoryStream(GetRawMessage(id)))); }
                catch (Exception e) when (e is InvalidDataException or FormatException or IOException) { }
            }
            var sent = DateTimeOffset.FromUnixTimeMilliseconds(date);
            lock (_gate)
            {
                EnsureTx();
                foreach (var w in refs)
                {
                    if (w.Kind == WebKind.Page && sent < now - rules.LinkBackfill) continue;
                    var notBefore = w.Kind == WebKind.Page ? (sent + rules.LinkDelay).ToUnixTimeMilliseconds() : 0;
                    Cmd(_db, _tx, "INSERT INTO web(url, kind, not_before) VALUES($u,$k,$nb) ON CONFLICT(url) DO NOTHING",
                        ("$u", w.Url), ("$k", (int)w.Kind), ("$nb", notBefore)).Run();
                    Cmd(_db, _tx, "INSERT OR IGNORE INTO message_web(message_id, web_id) SELECT $m, id FROM web WHERE url=$u",
                        ("$m", id), ("$u", w.Url)).Run();
                }
                Cmd(_db, _tx, "UPDATE messages SET web_scan=1 WHERE id=$id", ("$id", id)).Run();
            }
        }
        Checkpoint();
        return batch.Count;
    }

    /// <summary>The next web addresses to fetch: images first, oldest first, due ones only.</summary>
    public List<WebEntry> NextWebBatch(int max, WebRules rules, DateTimeOffset now)
    {
        var pagesAllowed = WebBytes() < rules.PageBudgetBytes;
        var list = new List<WebEntry>();
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, """
                SELECT id, url, kind, attempts FROM web
                WHERE status=0 AND not_before<=$now AND next_try<=$now AND ($pages=1 OR kind=1)
                ORDER BY kind, id LIMIT $n
                """, ("$now", now.ToUnixTimeMilliseconds()), ("$pages", pagesAllowed ? 1 : 0), ("$n", max)).ExecuteReader();
            while (r.Read()) list.Add(new WebEntry { Id = r.GetInt64(0), Url = r.GetString(1), Kind = (WebKind)r.GetInt32(2), Attempts = r.GetInt32(3) });
        }
        return list;
    }

    /// <summary>The next batch with up to so many pictures and so many pages, so pages are not held up behind a long queue of pictures.</summary>
    public List<WebEntry> NextWebBatch(int maxImages, int maxPages, WebRules rules, DateTimeOffset now)
    {
        var pagesAllowed = WebBytes() < rules.PageBudgetBytes;
        var list = new List<WebEntry>();
        lock (_readGate)
            foreach (var (kind, max) in new[] { (WebKind.Image, maxImages), (WebKind.Page, pagesAllowed ? maxPages : 0) })
            {
                if (max <= 0) continue;
                using var r = Cmd(_rdb, null, """
                    SELECT id, url, kind, attempts FROM web
                    WHERE status=0 AND kind=$k AND not_before<=$now AND next_try<=$now
                    ORDER BY id LIMIT $n
                    """, ("$k", (int)kind), ("$now", now.ToUnixTimeMilliseconds()), ("$n", max)).ExecuteReader();
                while (r.Read()) list.Add(new WebEntry { Id = r.GetInt64(0), Url = r.GetString(1), Kind = (WebKind)r.GetInt32(2), Attempts = r.GetInt32(3) });
            }
        return list;
    }

    /// <summary>Stores what was saved for a web address. Content must already have passed <see cref="WebImport"/>.</summary>
    public void SaveWeb(long webId, byte[] content, string contentType, string? title, byte[]? screenshot, DateTimeOffset captured, string? finalUrl)
    {
        var hash = SHA256.HashData(content);
        var shot = screenshot != null ? SHA256.HashData(screenshot) : null;
        var (codec, data) = Codec.Compress(content, (int)Level, null);
        (BlobCodec codec, byte[] data)? shotData = screenshot != null ? Codec.Compress(screenshot, (int)Level, null) : null;
        lock (_gate)
        {
            EnsureTx();
            long size = 0;
            if (!BlobExists(hash)) { WriteBlob(hash, 2, codec, null, data, content.Length); size += data.Length; }
            if (shot != null && !BlobExists(shot)) { WriteBlob(shot, 2, shotData!.Value.codec, null, shotData.Value.data, screenshot!.Length); size += shotData.Value.data.Length; }
            Cmd(_db, _tx, """
                UPDATE web SET status=1, captured=$c, final_url=$f, title=$t, content_type=$ct, blob_hash=$b, shot_hash=$s, size=$sz, note=NULL
                WHERE id=$id
                """, ("$c", captured.ToUnixTimeMilliseconds()), ("$f", finalUrl), ("$t", title), ("$ct", contentType),
                ("$b", hash), ("$s", shot), ("$sz", size), ("$id", webId)).Run();
            Checkpoint();
        }
    }

    /// <summary>Records a failed attempt. It is tried again a day, then a week later, then given up.</summary>
    public void WebFailed(long webId, string reason, bool permanent, DateTimeOffset now)
    {
        lock (_gate)
        {
            EnsureTx();
            Cmd(_db, _tx, """
                UPDATE web SET attempts=attempts+1, note=$n,
                  status=CASE WHEN $p=1 OR attempts+1>=$max THEN 2 ELSE 0 END,
                  next_try=$now + CASE attempts WHEN 0 THEN 86400000 ELSE 604800000 END
                WHERE id=$id
                """, ("$n", reason.Length > 300 ? reason[..300] : reason), ("$p", permanent ? 1 : 0), ("$max", WebMaxAttempts),
                ("$now", now.ToUnixTimeMilliseconds()), ("$id", webId)).Run();
            Checkpoint();
        }
    }

    public long WebBytes()
    {
        lock (_readGate)
            return (long)(Cmd(_rdb, null, "SELECT COALESCE(SUM(size),0) FROM web WHERE status=1").One() ?? 0L);
    }

    public WebStats GetWebStats()
    {
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, """
                SELECT (SELECT COUNT(*) FROM web WHERE status=0), (SELECT COUNT(*) FROM web WHERE status=1 AND kind=1),
                       (SELECT COUNT(*) FROM web WHERE status=1 AND kind=2), (SELECT COUNT(*) FROM web WHERE status=2),
                       (SELECT COALESCE(SUM(size),0) FROM web WHERE status=1), (SELECT COUNT(*) FROM messages WHERE web_scan IS NULL)
                """).ExecuteReader();
            r.Read();
            return new WebStats
            {
                Waiting = r.GetInt64(0), SavedImages = r.GetInt64(1), SavedPages = r.GetInt64(2),
                Failed = r.GetInt64(3), Bytes = r.GetInt64(4), Unscanned = r.GetInt64(5),
            };
        }
    }

    private const string WebColumns = "w.id, w.url, w.kind, w.status, w.captured, w.title, w.content_type, w.blob_hash, w.shot_hash, w.size, w.note, w.attempts";

    private static WebEntry ReadWeb(Microsoft.Data.Sqlite.SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Url = r.GetString(1), Kind = (WebKind)r.GetInt32(2), Status = (WebStatus)r.GetInt32(3),
        Captured = r.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4)),
        Title = r.IsDBNull(5) ? null : r.GetString(5), ContentType = r.IsDBNull(6) ? null : r.GetString(6),
        BlobHash = r.IsDBNull(7) ? null : (byte[])r[7], ShotHash = r.IsDBNull(8) ? null : (byte[])r[8],
        Size = r.GetInt64(9), Note = r.IsDBNull(10) ? null : r.GetString(10), Attempts = r.GetInt32(11),
    };

    /// <summary>Saved web content for a message's images and links, by address.</summary>
    public Dictionary<string, WebEntry> GetWebForMessage(long messageId)
    {
        lock (_readGate)
        {
            var map = new Dictionary<string, WebEntry>(StringComparer.Ordinal);
            using var r = Cmd(_rdb, null, $"SELECT {WebColumns} FROM message_web mw JOIN web w ON w.id=mw.web_id WHERE mw.message_id=$m",
                ("$m", messageId)).ExecuteReader();
            while (r.Read()) { var e = ReadWeb(r); map[e.Url] = e; }
            return map;
        }
    }

    public WebEntry? GetWeb(long id)
    {
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, $"SELECT {WebColumns} FROM web w WHERE w.id=$id", ("$id", id)).ExecuteReader();
            return r.Read() ? ReadWeb(r) : null;
        }
    }

    /// <summary>The saved copy of a web address, if there is one (from any email).</summary>
    public WebEntry? GetWebByUrl(string url)
    {
        var u = WebLinks.Normalize(url);
        if (u == null) return null;
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, $"SELECT {WebColumns} FROM web w WHERE w.url=$u", ("$u", u)).ExecuteReader();
            return r.Read() ? ReadWeb(r) : null;
        }
    }

    /// <summary>Reads saved web content (an image, a cleaned page or a page picture).</summary>
    public byte[] ReadWebContent(byte[] hash) => ReadBlob(hash);
}
