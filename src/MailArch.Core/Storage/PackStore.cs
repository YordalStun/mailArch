namespace MailArch.Core.Storage;

/// <summary>Location of a blob inside the pack files.</summary>
public readonly record struct PackRef(int Pack, long Offset, int Length);

/// <summary>
/// Append-only pack files ("packs/pack-000001.mapk"). Each file starts with an 8 byte magic and
/// blobs are written back to back. The SQLite index is the source of truth: on open, any bytes
/// past the last blob the index knows about (left by a crash mid-write) are cut off.
/// Small, append-only files are fast to write, cheap to back up, and survive power loss.
/// </summary>
public sealed class PackStore : IDisposable
{
    private static readonly byte[] Magic = "MAPK\0\0\0\u0001"u8.ToArray();
    public const long DefaultMaxPackSize = 512L * 1024 * 1024;

    private readonly string _dir;
    private readonly long _maxPackSize;
    private readonly object _writeLock = new();
    private FileStream? _writer;
    private int _writerPack;
    private int _minNextPack;

    public PackStore(string directory, long maxPackSize = DefaultMaxPackSize)
    {
        _dir = directory;
        _maxPackSize = maxPackSize;
        Directory.CreateDirectory(_dir);
    }

    public string PathOf(int pack) => System.IO.Path.Combine(_dir, $"pack-{pack:D6}.mapk");

    /// <summary>Cuts packs back to what the index references and picks the pack to append to.</summary>
    public void Recover(IReadOnlyDictionary<int, long> committedEnds)
    {
        lock (_writeLock)
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "pack-*.mapk"))
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(file);
                if (!int.TryParse(name.AsSpan(5), out var pack)) continue;
                var end = committedEnds.TryGetValue(pack, out var e) ? e : Magic.Length;
                using var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
                if (fs.Length > end) fs.SetLength(end);
            }
        }
    }

    public PackRef Append(ReadOnlySpan<byte> data)
    {
        lock (_writeLock)
        {
            var w = EnsureWriter(data.Length);
            var offset = w.Position;
            w.Write(data);
            return new PackRef(_writerPack, offset, data.Length);
        }
    }

    /// <summary>Forces written blobs to disk. Call before committing the index transaction.</summary>
    public void Flush()
    {
        lock (_writeLock)
            _writer?.Flush(flushToDisk: true);
    }

    public byte[] Read(PackRef r)
    {
        lock (_writeLock)
        {
            if (_writer != null && r.Pack == _writerPack)
                _writer.Flush();
        }
        using var fs = new FileStream(PathOf(r.Pack), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.RandomAccess);
        fs.Position = r.Offset;
        var buf = new byte[r.Length];
        fs.ReadExactly(buf);
        return buf;
    }

    /// <summary>
    /// Closes the pack being written; the next blob starts a new one. Returns the highest pack number
    /// so far: those packs are never appended to again, so they can be rewritten safely.
    /// </summary>
    public int StartNewPack()
    {
        lock (_writeLock)
        {
            var last = Math.Max(_writerPack, List().Select(p => p.pack).DefaultIfEmpty(0).Max());
            _writer?.Flush(flushToDisk: true);
            _writer?.Dispose();
            _writer = null;
            _writerPack = last;
            _minNextPack = last + 1;
            return last;
        }
    }

    /// <summary>Pack files with their sizes.</summary>
    public List<(int pack, long size)> List() =>
        Directory.EnumerateFiles(_dir, "pack-*.mapk")
            .Select(f => (ok: int.TryParse(System.IO.Path.GetFileNameWithoutExtension(f).AsSpan(5), out var n), n, size: new FileInfo(f).Length))
            .Where(x => x.ok).Select(x => (x.n, x.size)).OrderBy(x => x.n).ToList();

    /// <summary>Deletes a pack nothing refers to any more (after its contents were moved and committed).</summary>
    public void Delete(int pack)
    {
        lock (_writeLock)
        {
            if (_writer != null && pack == _writerPack) throw new InvalidOperationException("Cannot delete the pack being written.");
            File.Delete(PathOf(pack));
        }
    }

    public long TotalBytes() =>
        Directory.EnumerateFiles(_dir, "pack-*.mapk").Sum(f => new FileInfo(f).Length);

    private FileStream EnsureWriter(int incoming)
    {
        if (_writer != null && _writer.Length + incoming <= _maxPackSize)
            return _writer;

        if (_writer == null)
        {
            // Continue the newest pack if there is room.
            var last = Directory.EnumerateFiles(_dir, "pack-*.mapk")
                .Select(f => int.TryParse(System.IO.Path.GetFileNameWithoutExtension(f).AsSpan(5), out var n) ? n : 0)
                .DefaultIfEmpty(0).Max();
            if (last > 0 && last >= _minNextPack && new FileInfo(PathOf(last)).Length + incoming <= _maxPackSize)
            {
                _writerPack = last;
                _writer = Open(last, create: false);
                return _writer;
            }
            _writerPack = Math.Max(last, _minNextPack - 1);
        }

        _writer?.Flush(flushToDisk: true);
        _writer?.Dispose();
        _writerPack++;
        _writer = Open(_writerPack, create: true);
        return _writer;
    }

    private FileStream Open(int pack, bool create)
    {
        var fs = new FileStream(PathOf(pack), create ? FileMode.CreateNew : FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        if (create)
            fs.Write(Magic);
        fs.Seek(0, SeekOrigin.End);
        return fs;
    }

    public static int HeaderSize => Magic.Length;

    public void Dispose()
    {
        lock (_writeLock)
        {
            _writer?.Flush(flushToDisk: true);
            _writer?.Dispose();
            _writer = null;
        }
    }
}
