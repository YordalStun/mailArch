using System.Security.Cryptography;
using MailArch.Core.Web;
using ZstdSharp;

namespace MailArch.Core.Storage;

/// <summary>What <see cref="MailArchive.Optimize"/> is doing, for a progress display.</summary>
public sealed class OptimizeProgress
{
    public OptimizeStep Step { get; init; }
    public long Done { get; init; }
    public long Total { get; init; }
    /// <summary>Space saved so far in this run (bytes).</summary>
    public long Saved { get; init; }
    public string Detail { get; init; } = "";
}

public enum OptimizeStep { Learning, Batching, Photos, FreeingSpace, Done }

public sealed class OptimizeResult
{
    public int Dictionaries { get; set; }
    public int Blocks { get; set; }
    /// <summary>JPEG attachments recompressed losslessly with JPEG XL.</summary>
    public int Photos { get; set; }
    public long Messages { get; set; }
    /// <summary>Saved web pages packed together into blocks.</summary>
    public long Pages { get; set; }
    /// <summary>Pages saved before pictures and fonts were stored on their own, now split.</summary>
    public int PagesSplit { get; set; }
    public int PacksRewritten { get; set; }
    /// <summary>Bytes on disk before and after (pack files only).</summary>
    public long Before { get; set; }
    public long After { get; set; }
    public long Saved => Math.Max(0, Before - After);
}

/// <summary>
/// Recompressing what is already archived. Messages are first stored one by one (so a backup is
/// never held up), which cannot use what similar emails have in common. Optimize later packs the
/// text of about 1 MB of consecutive messages into one zstd block, which in tests made the stored
/// text about 40% smaller, then rewrites the pack files to give the freed space back.
/// Each step is checked and committed before the old copy is let go, so stopping it, or a crash,
/// at any point loses nothing; running it again carries on where it stopped.
/// </summary>
public sealed partial class MailArchive
{
    /// <summary>Raw text per block. Larger compresses better; opening a message decompresses its block (about 6 ms per MB).</summary>
    public const int BlockTargetBytes = 1024 * 1024;
    private const int BlockCacheSize = 24;
    private const int DictionaryMaxSamples = 2000;
    private const int DictionaryMinMessages = 200;

    private readonly Dictionary<long, LinkedListNode<(long id, byte[] data)>> _blockIndex = new();
    private readonly LinkedList<(long id, byte[] data)> _blockLru = new();
    private readonly SemaphoreSlim _optimizing = new(1, 1);

    public bool IsOptimizing => _optimizing.CurrentCount == 0;

    private byte[] GetBlock(long id)
    {
        lock (_blockLru)
        {
            if (_blockIndex.TryGetValue(id, out var hit))
            {
                _blockLru.Remove(hit);
                _blockLru.AddFirst(hit);
                return hit.Value.data;
            }
        }
        PackRef pr;
        int rlen;
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, "SELECT pack, offset, clen, rlen FROM blocks WHERE id=$id", ("$id", id)).ExecuteReader();
            if (!r.Read()) throw new InvalidDataException("A block of stored mail is missing from the index.");
            pr = new PackRef(r.GetInt32(0), r.GetInt64(1), r.GetInt32(2));
            rlen = r.GetInt32(3);
        }
        var data = Codec.Decompress(BlobCodec.Zstd, _packs.Read(pr), rlen, null);
        lock (_blockLru)
        {
            if (!_blockIndex.ContainsKey(id))
            {
                _blockIndex[id] = _blockLru.AddFirst((id, data));
                while (_blockLru.Count > BlockCacheSize)
                {
                    _blockIndex.Remove(_blockLru.Last!.Value.id);
                    _blockLru.RemoveLast();
                }
            }
        }
        return data;
    }

    /// <summary>
    /// Relearns compression dictionaries, packs single messages into blocks, and gives freed space
    /// back. Safe to run while a backup is running, and to stop at any time.
    /// Returns null if another Optimize is already running.
    /// </summary>
    public OptimizeResult? Optimize(IProgress<OptimizeProgress>? progress = null, CancellationToken ct = default)
    {
        if (!_optimizing.Wait(0)) return null;
        try
        {
            var result = new OptimizeResult { Before = _packs.TotalBytes() };
            long saved = 0;
            void Report(OptimizeStep step, long done, long total, string detail = "") =>
                progress?.Report(new OptimizeProgress { Step = step, Done = done, Total = total, Saved = saved, Detail = detail });

            result.Dictionaries = RelearnDictionaries(Report, ct);
            BatchMessages(result, Report, n => saved += n, ct);
            SplitOldPages(result, ct);
            BatchPages(result, Report, n => saved += n, ct);
            PackPhotos(result, Report, n => saved += n, ct);
            FreeSpace(result, Report, ct);
            result.After = _packs.TotalBytes();
            saved = result.Saved;
            Report(OptimizeStep.Done, 1, 1);
            return result;
        }
        finally
        {
            _optimizing.Release();
        }
    }

    // ───────────────────────── 1. dictionaries ─────────────────────────

    /// <summary>
    /// A dictionary is learned from an account's first 1000 messages and helps compress each new one
    /// until it is batched. As the account grows (here: doubles), a dictionary learned from a spread of
    /// all its mail fits better.
    /// </summary>
    private int RelearnDictionaries(Action<OptimizeStep, long, long, string> report, CancellationToken ct)
    {
        var due = new List<(long account, int count)>();
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, """
                SELECT m.account_id, COUNT(*),
                       (SELECT d.samples FROM dictionaries d WHERE d.account_id=m.account_id ORDER BY d.id DESC LIMIT 1)
                FROM messages m GROUP BY m.account_id
                """).ExecuteReader();
            while (r.Read())
            {
                var count = r.GetInt32(1);
                int? trainedAt = r.IsDBNull(2) ? null : r.GetInt32(2);
                if (count >= DictionaryMinMessages && (trainedAt == null || count >= 2 * trainedAt))
                    due.Add((r.GetInt64(0), count));
            }
        }
        var made = 0;
        for (var i = 0; i < due.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (account, count) = due[i];
            report(OptimizeStep.Learning, i, due.Count, "");
            var hashes = new List<byte[]>();
            lock (_readGate)
            {
                using var r = Cmd(_rdb, null, "SELECT skeleton_hash FROM messages WHERE account_id=$a ORDER BY id", ("$a", account)).ExecuteReader();
                while (r.Read()) hashes.Add((byte[])r[0]);
            }
            var step = Math.Max(1, hashes.Count / DictionaryMaxSamples);
            var samples = new List<byte[]>();
            for (var k = 0; k < hashes.Count && samples.Count < DictionaryMaxSamples; k += step)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var s = ReadBlob(hashes[k]);
                    samples.Add(s.Length > SampleBytes ? s[..SampleBytes] : s);
                }
                catch (InvalidDataException) { } // checked by Verify; not needed here
            }
            var dict = Codec.TrainDictionary(samples);
            if (dict == null) continue;
            lock (_gate)
            {
                EnsureTx();
                // samples = messages in the account when learned, so the next relearn is due when it doubles.
                var id = (long)Cmd(_db, _tx, "INSERT INTO dictionaries(account_id, data, samples, created) VALUES($a,$d,$n,$t) RETURNING id",
                    ("$a", account), ("$d", dict), ("$n", count), ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).One()!;
                Checkpoint();
                _dicts[id] = dict;
                _accountDict[account] = id;
            }
            made++;
        }
        return made;
    }

    // ───────────────────────── 2. batching ─────────────────────────

    private sealed record Single(byte[] Hash, BlobCodec Codec, long? DictId, PackRef Ref, int RawLength);

    private void BatchMessages(OptimizeResult result, Action<OptimizeStep, long, long, string> report, Action<long> addSaved, CancellationToken ct)
    {
        // Message text not yet in a block, account by account, oldest first: consecutive mail is the most alike.
        var byAccount = new List<(long account, List<Single> items)>();
        var seen = new HashSet<string>();
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, """
                SELECT m.account_id, b.hash, b.codec, b.dict_id, b.pack, b.offset, b.clen, b.rlen
                FROM messages m JOIN blobs b ON b.hash = m.skeleton_hash
                WHERE b.codec <> 3 ORDER BY m.account_id, m.id
                """).ExecuteReader();
            while (r.Read())
            {
                var hash = (byte[])r[1];
                if (!seen.Add(Convert.ToHexString(hash))) continue;
                var account = r.GetInt64(0);
                if (byAccount.Count == 0 || byAccount[^1].account != account) byAccount.Add((account, new List<Single>()));
                byAccount[^1].items.Add(new Single(hash, (BlobCodec)r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt64(3),
                    new PackRef(r.GetInt32(4), r.GetInt64(5), r.GetInt32(6)), r.GetInt32(7)));
            }
        }

        PackIntoBlocks(byAccount.Select(a => ((long?)a.account, a.items)).ToList(), BlockTargetBytes, pages: false, result, report, addSaved, ct);
    }

    /// <summary>A bigger block for pages: a site's pages share most of their markup and styling.</summary>
    public const int PageBlockTargetBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Saved pages not yet in a block, packed together site by site (sites under one domain next to
    /// each other), so what pages of a site have in common is stored about once.
    /// </summary>
    private void BatchPages(OptimizeResult result, Action<OptimizeStep, long, long, string> report, Action<long> addSaved, CancellationToken ct)
    {
        var pages = new List<(string site, long id, Single item)>();
        var seen = new HashSet<string>();
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, $"""
                SELECT COALESCE(w.final_url, w.url), w.id, b.hash, b.codec, b.dict_id, b.pack, b.offset, b.clen, b.rlen
                FROM web w JOIN blobs b ON b.hash = w.blob_hash
                WHERE w.kind={(int)WebKind.Page} AND w.status={(int)WebStatus.Saved} AND b.codec <> 3
                """).ExecuteReader();
            while (r.Read())
            {
                var hash = (byte[])r[2];
                if (!seen.Add(Convert.ToHexString(hash))) continue;
                pages.Add((SiteKey(r.GetString(0)), r.GetInt64(1), new Single(hash, (BlobCodec)r.GetInt32(3), r.IsDBNull(4) ? null : r.GetInt64(4),
                    new PackRef(r.GetInt32(5), r.GetInt64(6), r.GetInt32(7)), r.GetInt32(8))));
            }
        }
        var ordered = pages.OrderBy(p => p.site, StringComparer.Ordinal).ThenBy(p => p.id).Select(p => p.item).ToList();
        PackIntoBlocks([(null, ordered)], PageBlockTargetBytes, pages: true, result, report, addSaved, ct);
    }

    /// <summary>
    /// Pages saved before pictures and fonts were stored on their own: split them now, the same way
    /// new pages are. A page that has nothing to split out is marked so it is not looked at again.
    /// </summary>
    private void SplitOldPages(OptimizeResult result, CancellationToken ct)
    {
        var todo = new List<byte[]>();
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, $"""
                SELECT DISTINCT blob_hash FROM web
                WHERE kind={(int)WebKind.Page} AND status={(int)WebStatus.Saved} AND content_type='text/html' AND blob_hash IS NOT NULL
                """).ExecuteReader();
            while (r.Read()) todo.Add((byte[])r[0]);
        }
        foreach (var old in todo)
        {
            ct.ThrowIfCancellationRequested();
            byte[] html;
            try { html = ReadBlob(old); }
            catch (Exception e) when (e is InvalidDataException or IOException or ZstdException) { continue; } // left for Verify
            var parts = new List<(byte[] hash, byte[] bytes)>();
            var split = SplitPage(html, parts);
            if (split == null)
            {
                lock (_gate)
                {
                    EnsureTx();
                    Cmd(_db, _tx, "UPDATE web SET content_type=$t WHERE blob_hash=$h AND content_type='text/html'", ("$t", WholePageType), ("$h", old)).Run();
                    Checkpoint();
                }
                continue;
            }
            var hash = SHA256.HashData(split);
            var (codec, data) = Codec.Compress(split, (int)Level, null);
            var packedParts = parts.Select(p => (p.hash, p.bytes.Length, packed: Codec.Compress(p.bytes, (int)Level, null))).ToList();
            lock (_gate)
            {
                EnsureTx();
                long written = 0;
                foreach (var (h, length, (pc, pd)) in packedParts)
                {
                    if (BlobExists(h)) continue;
                    WriteBlob(h, 2, pc, null, pd, length);
                    written += pd.Length;
                }
                if (!BlobExists(hash)) { WriteBlob(hash, 2, codec, null, data, split.Length); written += data.Length; }
                long oldLength;
                using (var r = Cmd(_db, _tx, "SELECT clen FROM blobs WHERE hash=$h", ("$h", old)).ExecuteReader())
                    oldLength = r.Read() ? r.GetInt64(0) : 0;
                Cmd(_db, _tx, "UPDATE web SET blob_hash=$n, content_type=$t, size=MAX(0, size - $old + $new) WHERE blob_hash=$h",
                    ("$n", hash), ("$t", SplitPageType), ("$old", oldLength), ("$new", written), ("$h", old)).Run();
                // The whole page is no longer used (unless the same bytes are also a message part): its space is freed later.
                Cmd(_db, _tx, """
                    DELETE FROM blobs WHERE hash=$h AND codec<>3
                      AND NOT EXISTS(SELECT 1 FROM web WHERE blob_hash=$h OR shot_hash=$h)
                      AND NOT EXISTS(SELECT 1 FROM parts WHERE blob_hash=$h)
                      AND NOT EXISTS(SELECT 1 FROM messages WHERE skeleton_hash=$h)
                    """, ("$h", old)).Run();
                Checkpoint();
            }
            result.PagesSplit++;
        }
    }

    /// <summary>"https://www.shop.example/a" → "example.shop.www": pages of one domain sort together.</summary>
    internal static string SiteKey(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? string.Join('.', u.Host.ToLowerInvariant().Split('.').Reverse()) : "";

    private void PackIntoBlocks(List<(long? account, List<Single> items)> groups, int target, bool pages, OptimizeResult result,
        Action<OptimizeStep, long, long, string> report, Action<long> addSaved, CancellationToken ct)
    {
        var total = groups.Sum(a => (long)a.items.Count);
        long done = 0;
        report(OptimizeStep.Batching, 0, total, "");
        // Blocks are compressed several at a time (zstd's best setting is slow), then written in order.
        var parallel = Math.Max(1, Math.Min(Environment.ProcessorCount - 1, 8));
        var pending = new List<(long? account, byte[] raw, List<(Single s, int offset)> members)>();

        void Flush()
        {
            var packed = new byte[pending.Count][];
            Parallel.For(0, pending.Count, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, i =>
            {
                using var c = new Compressor((int)CompressionLevel.Maximum);
                packed[i] = c.Wrap(pending[i].raw).ToArray();
                Check(pending[i].raw.Length, packed[i], pending[i].members);
            });
            for (var i = 0; i < pending.Count; i++)
            {
                addSaved(WriteBlock(pending[i].account, pending[i].raw.Length, packed[i], pending[i].members, result, pages));
                done += pending[i].members.Count;
            }
            pending.Clear();
            report(OptimizeStep.Batching, done, total, "");
        }

        foreach (var (account, items) in groups)
        {
            var buffer = new MemoryStream();
            var members = new List<(Single s, int offset)>();
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                byte[] text;
                try
                {
                    text = Codec.Decompress(item.Codec, _packs.Read(item.Ref), item.RawLength, item.DictId is { } d ? GetDictionary(d) : null);
                }
                catch (Exception e) when (e is InvalidDataException or IOException or ZstdException)
                {
                    done++; // unreadable: left exactly as it is for Verify to report
                    continue;
                }
                members.Add((item, (int)buffer.Length));
                buffer.Write(text);
                if (buffer.Length >= target)
                {
                    pending.Add((account, buffer.ToArray(), members));
                    buffer = new MemoryStream();
                    members = new List<(Single s, int offset)>();
                    if (pending.Count >= parallel) Flush();
                }
            }
            // Less than a block's worth stays single until more arrives.
            done += members.Count;
        }
        if (pending.Count > 0) Flush();
        report(OptimizeStep.Batching, total, total, "");
    }

    /// <summary>Checks a block gives every message back exactly, before the single copies are let go.</summary>
    private static void Check(int rawLength, byte[] packed, List<(Single s, int offset)> members)
    {
        var check = Codec.Decompress(BlobCodec.Zstd, packed, rawLength, null);
        foreach (var (s, offset) in members)
            if (!SHA256.HashData(check.AsSpan(offset, s.RawLength)).AsSpan().SequenceEqual(s.Hash))
                throw new InvalidDataException("A block did not give back its messages exactly; nothing was changed.");
    }

    private long WriteBlock(long? account, int rawLength, byte[] packed, List<(Single s, int offset)> members, OptimizeResult result, bool pages = false)
    {
        var before = members.Sum(m => (long)m.s.Ref.Length);
        if (packed.Length >= before) return 0; // nothing to gain (already tiny or incompressible)

        lock (_gate)
        {
            EnsureTx();
            var pr = _packs.Append(packed);
            var blockId = (long)Cmd(_db, _tx, "INSERT INTO blocks(account_id, pack, offset, clen, rlen, created) VALUES($a,$p,$o,$c,$r,$t) RETURNING id",
                ("$a", account), ("$p", pr.Pack), ("$o", pr.Offset), ("$c", pr.Length), ("$r", rawLength),
                ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).One()!;
            foreach (var (s, offset) in members)
            {
                // The message's share of the block, for the per-account size figures.
                var share = (long)Math.Round((double)pr.Length * s.RawLength / rawLength);
                Cmd(_db, _tx, """
                    UPDATE blobs SET codec=3, dict_id=NULL, block_id=$b, block_off=$off, pack=$p, offset=$o, clen=$c
                    WHERE hash=$h AND codec<>3
                    """, ("$b", blockId), ("$off", offset), ("$p", pr.Pack), ("$o", pr.Offset), ("$c", pr.Length), ("$h", s.Hash)).Run();
                if (pages)
                    Cmd(_db, _tx, "UPDATE web SET size=MAX(0, size - $old + $new) WHERE blob_hash=$h AND size > 0",
                        ("$old", s.Ref.Length), ("$new", share), ("$h", s.Hash)).Run();
                else
                    Cmd(_db, _tx, "UPDATE messages SET stored_size=MAX(0, stored_size - $old + $new) WHERE skeleton_hash=$h",
                        ("$old", s.Ref.Length), ("$new", share), ("$h", s.Hash)).Run();
            }
            Checkpoint();
        }
        result.Blocks++;
        if (pages) result.Pages += members.Count; else result.Messages += members.Count;
        return before - packed.Length;
    }

    // ───────────────────────── 3. photos ─────────────────────────

    /// <summary>
    /// JPEG attachments (and saved web pictures and page screenshots) are already compressed, so zstd cannot shrink them. JPEG XL can re-encode a
    /// JPEG's data about 20% smaller and rebuild the exact file. Each photo is rebuilt and compared
    /// before the smaller copy is kept; anything that does not come back exactly stays as it is.
    /// </summary>
    private void PackPhotos(OptimizeResult result, Action<OptimizeStep, long, long, string> report, Action<long> addSaved, CancellationToken ct)
    {
        if (!JpegXl.IsAvailable) return;
        var todo = new List<Single>();
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, """
                SELECT hash, codec, dict_id, pack, offset, clen, rlen FROM blobs
                WHERE kind IN (1,2) AND codec IN (0,1) AND tried IS NULL AND rlen >= 2048
                """).ExecuteReader();
            while (r.Read())
                todo.Add(new Single((byte[])r[0], (BlobCodec)r.GetInt32(1), r.IsDBNull(2) ? null : r.GetInt64(2),
                    new PackRef(r.GetInt32(3), r.GetInt64(4), r.GetInt32(5)), r.GetInt32(6)));
        }
        if (todo.Count == 0) return;
        report(OptimizeStep.Photos, 0, todo.Count, "");
        var parallel = Math.Max(1, Math.Min(Environment.ProcessorCount - 1, 8));
        long done = 0;
        foreach (var chunk in todo.Chunk(parallel * 4))
        {
            ct.ThrowIfCancellationRequested();
            var packed = new byte[]?[chunk.Length];
            Parallel.For(0, chunk.Length, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct }, i =>
            {
                var s = chunk[i];
                try
                {
                    var original = Codec.Decompress(s.Codec, _packs.Read(s.Ref), s.RawLength, null);
                    if (!JpegXl.LooksLikeJpeg(original)) return;
                    var jxl = JpegXl.Encode(original);
                    if (jxl == null || jxl.Length >= s.Ref.Length * Codec.StoreThreshold) return;
                    var back = JpegXl.Decode(jxl, original.Length);
                    if (SHA256.HashData(back).AsSpan().SequenceEqual(s.Hash)) packed[i] = jxl; // only if it is the exact file
                }
                catch (Exception e) when (e is InvalidDataException or IOException or ZstdException) { }
            });
            lock (_gate)
            {
                EnsureTx();
                for (var i = 0; i < chunk.Length; i++)
                {
                    var s = chunk[i];
                    if (packed[i] is { } jxl)
                    {
                        var to = _packs.Append(jxl);
                        Cmd(_db, _tx, "UPDATE blobs SET codec=4, dict_id=NULL, pack=$p, offset=$o, clen=$c, tried=1 WHERE hash=$h",
                            ("$p", to.Pack), ("$o", to.Offset), ("$c", to.Length), ("$h", s.Hash)).Run();
                        result.Photos++;
                        addSaved(s.Ref.Length - jxl.Length);
                    }
                    else
                        Cmd(_db, _tx, "UPDATE blobs SET tried=1 WHERE hash=$h", ("$h", s.Hash)).Run();
                }
                Checkpoint();
            }
            done += chunk.Length;
            report(OptimizeStep.Photos, done, todo.Count, "");
        }
    }

    // ───────────────────────── 4. freeing space ─────────────────────────

    /// <summary>
    /// Pack files are only ever appended to, so batched messages leave their old copies behind.
    /// Packs with enough dead space are rewritten: what is still used is copied to a new pack and
    /// committed, and only then is the old file deleted.
    /// </summary>
    private void FreeSpace(OptimizeResult result, Action<OptimizeStep, long, long, string> report, CancellationToken ct)
    {
        var last = _packs.StartNewPack(); // new mail goes to a fresh pack, so every pack up to here can be rewritten
        var live = new Dictionary<int, long>();
        lock (_gate)
        {
            using var r = Cmd(_db, _tx, """
                SELECT pack, SUM(clen) FROM (SELECT pack, clen FROM blobs WHERE codec<>3 UNION ALL SELECT pack, clen FROM blocks)
                GROUP BY pack
                """).ExecuteReader();
            while (r.Read()) live[r.GetInt32(0)] = r.GetInt64(1);
        }
        var candidates = _packs.List().Where(p => p.pack <= last)
            .Select(p => (p.pack, p.size, dead: p.size - PackStore.HeaderSize - live.GetValueOrDefault(p.pack)))
            // Rewrite packs at least a tenth dead; drop ones nothing uses (also left by a stop mid-way).
            .Where(p => !live.ContainsKey(p.pack) || (p.dead > 0 && p.dead >= p.size / 10))
            .ToList();
        var totalBytes = candidates.Sum(c => c.size - c.dead);
        long moved = 0;
        report(OptimizeStep.FreeingSpace, 0, Math.Max(1, totalBytes), "");

        foreach (var (pack, _, _) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var items = new List<(bool block, long blockId, byte[]? hash, long offset, int length)>();
            lock (_gate)
            {
                using (var r = Cmd(_db, _tx, "SELECT hash, offset, clen FROM blobs WHERE pack=$p AND codec<>3", ("$p", pack)).ExecuteReader())
                    while (r.Read()) items.Add((false, 0, (byte[])r[0], r.GetInt64(1), r.GetInt32(2)));
                using (var r = Cmd(_db, _tx, "SELECT id, offset, clen FROM blocks WHERE pack=$p", ("$p", pack)).ExecuteReader())
                    while (r.Read()) items.Add((true, r.GetInt64(0), null, r.GetInt64(1), r.GetInt32(2)));
            }
            items.Sort((a, b) => a.offset.CompareTo(b.offset));
            long sinceCommit = 0;
            foreach (var it in items)
            {
                ct.ThrowIfCancellationRequested();
                var data = _packs.Read(new PackRef(pack, it.offset, it.length));
                lock (_gate)
                {
                    EnsureTx();
                    var to = _packs.Append(data);
                    if (it.block)
                    {
                        Cmd(_db, _tx, "UPDATE blocks SET pack=$np, offset=$no WHERE id=$id", ("$np", to.Pack), ("$no", to.Offset), ("$id", it.blockId)).Run();
                        Cmd(_db, _tx, "UPDATE blobs SET pack=$np, offset=$no WHERE block_id=$id", ("$np", to.Pack), ("$no", to.Offset), ("$id", it.blockId)).Run();
                    }
                    else
                        Cmd(_db, _tx, "UPDATE blobs SET pack=$np, offset=$no WHERE hash=$h", ("$np", to.Pack), ("$no", to.Offset), ("$h", it.hash)).Run();
                }
                moved += it.length;
                sinceCommit += it.length;
                if (sinceCommit >= 32L * 1024 * 1024)
                {
                    Checkpoint();
                    sinceCommit = 0;
                    report(OptimizeStep.FreeingSpace, moved, totalBytes, "");
                }
            }
            Checkpoint(); // everything this pack held now lives elsewhere, for good
            _packs.Delete(pack);
            result.PacksRewritten++;
            report(OptimizeStep.FreeingSpace, moved, totalBytes, "");
        }
    }
}
