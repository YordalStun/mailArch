using System.Collections.Concurrent;
using System.Security.Cryptography;
using MailArch.Core.Search;
using Microsoft.Data.Sqlite;

namespace MailArch.Core.Storage;

public sealed class StoreResult
{
    public long MessageId { get; init; }
    public bool NewMessage { get; init; }
    public bool NewLocation { get; init; }
    public long BytesWritten { get; init; }
}

public sealed class MessageQuery
{
    public long? AccountId { get; set; }
    public long? FolderId { get; set; }
    public string? Search { get; set; }
    public int Offset { get; set; }
    public int Limit { get; set; } = 500;
}

/// <summary>
/// The local archive: a SQLite index (archive.db) plus compressed pack files (packs/).
/// Writes (from the sync engine) go through one connection and are batched into
/// transactions that are committed by <see cref="Checkpoint"/>. Reads (viewer, export)
/// use a second connection, so browsing stays fast while a backup is running.
/// </summary>
public sealed partial class MailArchive : IDisposable
{
    public const int DictionarySampleCount = 1000;
    private const int SampleBytes = 32 * 1024;

    private readonly object _gate = new();
    private readonly object _readGate = new();
    private readonly SqliteConnection _db;
    private readonly SqliteConnection _rdb;
    private readonly PackStore _packs;
    private SqliteTransaction? _tx;
    private readonly ConcurrentDictionary<long, byte[]> _dicts = new();
    private readonly ConcurrentDictionary<long, long> _accountDict = new();
    private readonly ConcurrentDictionary<long, List<byte[]>> _samples = new();
    private readonly ConcurrentDictionary<long, byte> _training = new();

    public string Root { get; }
    public CompressionLevel Level { get; set; }

    private MailArchive(string root, CompressionLevel level)
    {
        Root = root;
        Level = level;
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "archive.db");
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        _db.Open();
        Exec(_db, null, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-65536;");
        Exec(_db, null, Schema.Sql);
        Exec(_db, null, "INSERT OR IGNORE INTO meta(key,value) VALUES('schema', $v)", ("$v", Schema.Version.ToString()));
        Migrate();

        _rdb = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        _rdb.Open();
        Exec(_rdb, null, "PRAGMA query_only=1; PRAGMA cache_size=-32768;");

        _packs = new PackStore(Path.Combine(root, "packs"));
        var ends = new Dictionary<int, long>();
        using (var r = Cmd(_db, null, """
                   SELECT pack, MAX(e) FROM (SELECT pack, offset + clen AS e FROM blobs WHERE codec<>3
                                             UNION ALL SELECT pack, offset + clen FROM blocks) GROUP BY pack
                   """).ExecuteReader())
            while (r.Read()) ends[r.GetInt32(0)] = r.GetInt64(1);
        _packs.Recover(ends);

        using (var r = Cmd(_db, null, "SELECT id, account_id, data FROM dictionaries ORDER BY id").ExecuteReader())
            while (r.Read())
            {
                _dicts[r.GetInt64(0)] = (byte[])r[2];
                _accountDict[r.GetInt64(1)] = r.GetInt64(0);
            }
    }

    public static MailArchive Open(string root, CompressionLevel level = CompressionLevel.Maximum) => new(root, level);

    /// <summary>Brings an archive made by an older version up to date. Only ever adds.</summary>
    private void Migrate()
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var r = Cmd(_db, null, "PRAGMA table_info(accounts)").ExecuteReader())
            while (r.Read()) cols.Add(r.GetString(1));
        if (!cols.Contains("options"))
            Exec(_db, null, "ALTER TABLE accounts ADD COLUMN options TEXT");
        cols.Clear();
        using (var r = Cmd(_db, null, "PRAGMA table_info(messages)").ExecuteReader())
            while (r.Read()) cols.Add(r.GetString(1));
        if (!cols.Contains("web_scan"))
            Exec(_db, null, "ALTER TABLE messages ADD COLUMN web_scan INTEGER; CREATE INDEX IF NOT EXISTS messages_web_scan ON messages(web_scan);");
        cols.Clear();
        using (var r = Cmd(_db, null, "PRAGMA table_info(blobs)").ExecuteReader())
            while (r.Read()) cols.Add(r.GetString(1));
        if (!cols.Contains("block_id"))
            Exec(_db, null, "ALTER TABLE blobs ADD COLUMN block_id INTEGER; ALTER TABLE blobs ADD COLUMN block_off INTEGER;");
        if (!cols.Contains("tried"))
            Exec(_db, null, "ALTER TABLE blobs ADD COLUMN tried INTEGER"); // 1 = Optimize has looked at this attachment
        Exec(_db, null, "CREATE INDEX IF NOT EXISTS blobs_pack ON blobs(pack, offset)");
        Exec(_db, null, "CREATE INDEX IF NOT EXISTS web_final ON web(final_url) WHERE final_url IS NOT NULL");
        Exec(_db, null, "CREATE INDEX IF NOT EXISTS web_blob ON web(blob_hash) WHERE blob_hash IS NOT NULL");
        Exec(_db, null, "UPDATE meta SET value=$v WHERE key='schema' AND CAST(value AS INTEGER) < $v", ("$v", Schema.Version.ToString()));
    }

    // ───────────────────────── writing messages ─────────────────────────

    /// <summary>
    /// Stores a message seen in a folder. If the exact same message is already archived
    /// for this account (same bytes), only a new location is recorded.
    /// </summary>
    public StoreResult StoreMessage(long accountId, long folderId, long uidValidity, long uid, string? remoteKey,
        byte[] raw, MailFlags flags, DateTimeOffset? internalDate, string? labels = null)
    {
        var rawHash = SHA256.HashData(raw);
        var now = DateTimeOffset.UtcNow;

        lock (_gate)
        {
            var existing = FindByHash(accountId, rawHash);
            if (existing != null)
            {
                EnsureTx();
                var added = UpsertLocation(existing.Value, folderId, uidValidity, uid, remoteKey, flags, labels, now);
                return new StoreResult { MessageId = existing.Value, NewLocation = added };
            }
        }

        // The expensive work (parsing, hashing, compression) happens outside the lock so accounts sync in parallel.
        var split = MimeSplitter.Split(raw);
        var facts = MessageText.Extract(split.Message);
        var level = (int)Level;

        var attachments = new List<(PartListing part, byte[] hash, BlobCodec codec, byte[]? data)>();
        foreach (var p in split.Parts.Where(p => p.Extracted != null))
        {
            var h = SHA256.HashData(p.Extracted!.Decoded);
            bool known;
            lock (_gate) known = BlobExists(h);
            if (known) { attachments.Add((p, h, default, null)); continue; }
            var (codec, data) = Codec.Compress(p.Extracted.Decoded, level, null);
            attachments.Add((p, h, codec, data));
        }

        var skHash = SHA256.HashData(split.Skeleton);
        var dictId = _accountDict.TryGetValue(accountId, out var d) ? d : (long?)null;
        var (skCodec, skData) = Codec.Compress(split.Skeleton, level, dictId is { } id ? _dicts[id] : null);

        long written = 0;
        long messageId;
        lock (_gate)
        {
            EnsureTx();
            var raced = FindByHash(accountId, rawHash);
            if (raced != null)
            {
                var added = UpsertLocation(raced.Value, folderId, uidValidity, uid, remoteKey, flags, labels, now);
                return new StoreResult { MessageId = raced.Value, NewLocation = added };
            }

            long storedSize = 0;
            foreach (var (part, hash, codec, data) in attachments)
            {
                if (data != null && !BlobExists(hash))
                {
                    WriteBlob(hash, 1, codec, null, data, part.Extracted!.Decoded.Length);
                    written += data.Length;
                    storedSize += data.Length;
                }
            }
            if (!BlobExists(skHash))
            {
                WriteBlob(skHash, 0, skCodec, skCodec == BlobCodec.ZstdDict ? dictId : null, skData, split.Skeleton.Length);
                written += skData.Length;
                storedSize += skData.Length;
            }

            var date = facts.Date ?? internalDate ?? now;
            messageId = (long)Cmd(_db, _tx, """
                INSERT INTO messages(account_id, raw_hash, skeleton_hash, raw_size, stored_size, message_id, subject,
                    from_name, from_addr, to_addrs, date, attachments, snippet, archived)
                VALUES($a,$rh,$sh,$rs,$ss,$mid,$sub,$fn,$fa,$to,$dt,$att,$sn,$now) RETURNING id
                """,
                ("$a", accountId), ("$rh", rawHash), ("$sh", skHash), ("$rs", raw.LongLength), ("$ss", storedSize),
                ("$mid", facts.MessageId), ("$sub", facts.Subject), ("$fn", facts.FromName), ("$fa", facts.FromAddress),
                ("$to", facts.To), ("$dt", date.ToUnixTimeMilliseconds()),
                ("$att", split.Parts.Count(p => !p.Inline)), ("$sn", facts.Snippet), ("$now", now.ToUnixTimeMilliseconds())).One()!;

            var byPart = attachments.ToDictionary(a => a.part.Index, a => a.hash);
            foreach (var p in split.Parts)
            {
                var e = p.Extracted;
                Cmd(_db, _tx, """
                    INSERT INTO parts(message_id, idx, filename, content_type, size, inline, content_id, blob_hash, offset, enc_len, line_len, crlf)
                    VALUES($m,$i,$fn,$ct,$sz,$in,$cid,$bh,$off,$el,$ll,$cr)
                    """,
                    ("$m", messageId), ("$i", p.Index), ("$fn", p.FileName), ("$ct", p.ContentType), ("$sz", p.Size),
                    ("$in", p.Inline ? 1 : 0), ("$cid", p.ContentId), ("$bh", e != null ? byPart[p.Index] : null),
                    ("$off", e?.Offset), ("$el", e?.EncodedLength), ("$ll", e?.LineLength), ("$cr", e == null ? null : e.Crlf ? 1 : 0))
                    .Run();
            }

            Cmd(_db, _tx, "INSERT INTO fts(rowid, subject, sender, recipients, body, files) VALUES($id,$s,$f,$r,$b,$x)",
                ("$id", messageId), ("$s", facts.Subject), ("$f", facts.FromName + " " + facts.FromAddress),
                ("$r", facts.Recipients), ("$b", facts.Body), ("$x", string.Join(" ", split.Parts.Select(p => p.FileName))))
                .Run();

            UpsertLocation(messageId, folderId, uidValidity, uid, remoteKey, flags, labels, now);
        }

        CollectSample(accountId, split.Skeleton);
        return new StoreResult { MessageId = messageId, NewMessage = true, NewLocation = true, BytesWritten = written };
    }

    /// <summary>
    /// Records that a known message (matched by Message-ID and exact size) also lives in this folder,
    /// so it does not have to be downloaded again. Returns false if no such message exists.
    /// </summary>
    public bool TryLinkExisting(long accountId, string messageIdHeader, long rawSize, long folderId, long uidValidity, long uid,
        MailFlags flags, string? labels = null)
    {
        lock (_gate)
        {
            var id = Cmd(_db, _tx, "SELECT id FROM messages WHERE account_id=$a AND message_id=$m AND raw_size=$s LIMIT 1",
                ("$a", accountId), ("$m", messageIdHeader), ("$s", rawSize)).One();
            if (id is not long mid) return false;
            EnsureTx();
            UpsertLocation(mid, folderId, uidValidity, uid, null, flags, labels, DateTimeOffset.UtcNow);
            return true;
        }
    }

    private void CollectSample(long accountId, byte[] skeleton)
    {
        if (_accountDict.ContainsKey(accountId)) return;
        var list = _samples.GetOrAdd(accountId, _ => new List<byte[]>());
        List<byte[]>? train = null;
        lock (list)
        {
            if (list.Count < DictionarySampleCount)
                list.Add(skeleton.Length > SampleBytes ? skeleton[..SampleBytes] : skeleton);
            if (list.Count >= DictionarySampleCount && _training.TryAdd(accountId, 0))
                train = list.ToList();
        }
        if (train == null) return;

        var dict = Codec.TrainDictionary(train);
        if (dict == null) return;
        lock (_gate)
        {
            EnsureTx();
            var id = (long)Cmd(_db, _tx, "INSERT INTO dictionaries(account_id, data, samples, created) VALUES($a,$d,$n,$t) RETURNING id",
                ("$a", accountId), ("$d", dict), ("$n", train.Count), ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).One()!;
            _dicts[id] = dict;
            _accountDict[accountId] = id;
        }
        _samples.TryRemove(accountId, out _);
    }

    private long? FindByHash(long accountId, byte[] rawHash) =>
        Cmd(_db, _tx, "SELECT id FROM messages WHERE account_id=$a AND raw_hash=$h", ("$a", accountId), ("$h", rawHash))
            .One() is long id ? id : null;

    private bool BlobExists(byte[] hash) =>
        Cmd(_db, _tx, "SELECT 1 FROM blobs WHERE hash=$h", ("$h", hash)).One() != null;

    private void WriteBlob(byte[] hash, int kind, BlobCodec codec, long? dictId, byte[] data, int rawLength)
    {
        var r = _packs.Append(data);
        Cmd(_db, _tx, "INSERT INTO blobs(hash, kind, codec, dict_id, pack, offset, clen, rlen) VALUES($h,$k,$c,$d,$p,$o,$cl,$rl)",
            ("$h", hash), ("$k", kind), ("$c", (int)codec), ("$d", dictId), ("$p", r.Pack), ("$o", r.Offset), ("$cl", r.Length), ("$rl", rawLength))
            .Run();
    }

    private bool UpsertLocation(long messageId, long folderId, long uidValidity, long uid, string? remoteKey, MailFlags flags, string? labels, DateTimeOffset now)
    {
        var existing = remoteKey != null
            ? Cmd(_db, _tx, "SELECT id FROM locations WHERE folder_id=$f AND remote_key=$k", ("$f", folderId), ("$k", remoteKey)).One()
            : Cmd(_db, _tx, "SELECT id FROM locations WHERE folder_id=$f AND uidvalidity=$v AND uid=$u AND remote_key IS NULL",
                ("$f", folderId), ("$v", uidValidity), ("$u", uid)).One();
        var t = now.ToUnixTimeMilliseconds();
        if (existing is long locId)
        {
            Cmd(_db, _tx, "UPDATE locations SET message_id=$m, flags=$fl, labels=$lb, last_seen=$t, deleted_at=NULL WHERE id=$id",
                ("$m", messageId), ("$fl", (int)flags), ("$lb", labels), ("$t", t), ("$id", locId)).Run();
            return false;
        }
        Cmd(_db, _tx, """
            INSERT INTO locations(message_id, folder_id, uidvalidity, uid, remote_key, flags, labels, first_seen, last_seen)
            VALUES($m,$f,$v,$u,$k,$fl,$lb,$t,$t)
            """,
            ("$m", messageId), ("$f", folderId), ("$v", uidValidity), ("$u", uid), ("$k", remoteKey),
            ("$fl", (int)flags), ("$lb", labels), ("$t", t)).Run();
        return true;
    }

    // ───────────────────────── sync bookkeeping ─────────────────────────

    /// <summary>UIDs already archived for this folder and UIDVALIDITY, with their last known flags.</summary>
    public Dictionary<long, MailFlags> GetKnownUids(long folderId, long uidValidity)
    {
        lock (_gate)
        {
            var map = new Dictionary<long, MailFlags>();
            using var r = Cmd(_db, _tx, "SELECT uid, flags FROM locations WHERE folder_id=$f AND uidvalidity=$v AND remote_key IS NULL AND deleted_at IS NULL",
                ("$f", folderId), ("$v", uidValidity)).ExecuteReader();
            while (r.Read()) map[r.GetInt64(0)] = (MailFlags)r.GetInt32(1);
            return map;
        }
    }

    public HashSet<string> GetKnownRemoteKeys(long folderId)
    {
        lock (_gate)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            using var r = Cmd(_db, _tx, "SELECT remote_key FROM locations WHERE folder_id=$f AND remote_key IS NOT NULL AND deleted_at IS NULL",
                ("$f", folderId)).ExecuteReader();
            while (r.Read()) set.Add(r.GetString(0));
            return set;
        }
    }

    /// <summary>Messages in a folder tracked by key (POP3, local sources), with their current flags.</summary>
    public Dictionary<string, MailFlags> GetRemoteKeyFlags(long folderId)
    {
        lock (_gate)
        {
            var map = new Dictionary<string, MailFlags>(StringComparer.Ordinal);
            using var r = Cmd(_db, _tx, "SELECT remote_key, flags FROM locations WHERE folder_id=$f AND remote_key IS NOT NULL AND deleted_at IS NULL",
                ("$f", folderId)).ExecuteReader();
            while (r.Read()) map[r.GetString(0)] = (MailFlags)r.GetInt32(1);
            return map;
        }
    }

    public void UpdateFlags(long folderId, string remoteKey, MailFlags flags)
    {
        lock (_gate)
        {
            EnsureTx();
            Cmd(_db, _tx, "UPDATE locations SET flags=$fl, last_seen=$t WHERE folder_id=$f AND remote_key=$k AND deleted_at IS NULL",
                ("$fl", (int)flags), ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$f", folderId), ("$k", remoteKey)).Run();
        }
    }

    public void UpdateFlags(long folderId, long uidValidity, long uid, MailFlags flags, string? labels = null)
    {
        lock (_gate)
        {
            EnsureTx();
            Cmd(_db, _tx, "UPDATE locations SET flags=$fl, labels=COALESCE($lb, labels), last_seen=$t WHERE folder_id=$f AND uidvalidity=$v AND uid=$u AND remote_key IS NULL",
                ("$fl", (int)flags), ("$lb", labels), ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                ("$f", folderId), ("$v", uidValidity), ("$u", uid)).Run();
        }
    }

    /// <summary>Marks messages that vanished from the server. They are never removed from the archive.</summary>
    public int MarkDeletedOnServer(long folderId, long uidValidity, IEnumerable<long> uids)
    {
        lock (_gate)
        {
            EnsureTx();
            var n = 0;
            var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var uid in uids)
                n += Cmd(_db, _tx, "UPDATE locations SET deleted_at=$t WHERE folder_id=$f AND uidvalidity=$v AND uid=$u AND remote_key IS NULL AND deleted_at IS NULL",
                    ("$t", t), ("$f", folderId), ("$v", uidValidity), ("$u", uid)).Run();
            return n;
        }
    }

    public int MarkDeletedOnServer(long folderId, IEnumerable<string> remoteKeys)
    {
        lock (_gate)
        {
            EnsureTx();
            var n = 0;
            var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var k in remoteKeys)
                n += Cmd(_db, _tx, "UPDATE locations SET deleted_at=$t WHERE folder_id=$f AND remote_key=$k AND deleted_at IS NULL",
                    ("$t", t), ("$f", folderId), ("$k", k)).Run();
            return n;
        }
    }

    /// <summary>
    /// After the server reset a folder's UIDVALIDITY and the folder was synced again,
    /// drops the old locations of messages that were found again and marks the rest deleted.
    /// </summary>
    public void RetireOldUidValidity(long folderId, long currentValidity)
    {
        lock (_gate)
        {
            EnsureTx();
            Cmd(_db, _tx, """
                DELETE FROM locations WHERE folder_id=$f AND remote_key IS NULL AND uidvalidity<>$v
                  AND message_id IN (SELECT message_id FROM locations WHERE folder_id=$f AND uidvalidity=$v)
                """, ("$f", folderId), ("$v", currentValidity)).Run();
            Cmd(_db, _tx, "UPDATE locations SET deleted_at=$t WHERE folder_id=$f AND remote_key IS NULL AND uidvalidity<>$v AND deleted_at IS NULL",
                ("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$f", folderId), ("$v", currentValidity)).Run();
        }
    }

    /// <summary>Makes everything written so far durable: pack data is flushed to disk, then the index commits.</summary>
    public void Checkpoint()
    {
        lock (_gate)
        {
            if (_tx == null) return;
            _packs.Flush();
            _tx.Commit();
            _tx.Dispose();
            _tx = null;
        }
    }

    private void EnsureTx() => _tx ??= _db.BeginTransaction();

    // ───────────────────────── accounts and folders ─────────────────────────

    public long SaveAccount(Account a)
    {
        lock (_gate)
        {
            EnsureTx();
            var p = new (string, object?)[]
            {
                ("$n", a.Name), ("$e", a.Email), ("$p", (int)a.Provider), ("$au", (int)a.Auth), ("$h", a.Host), ("$po", a.Port),
                ("$s", (int)a.Security), ("$u", a.UserName), ("$sec", a.ProtectedSecret), ("$ci", a.OAuthClientId),
                ("$cs", a.OAuthClientSecret), ("$en", a.Enabled ? 1 : 0), ("$ex", string.Join("\n", a.ExcludedFolders)),
                ("$ls", a.LastSuccess?.ToUnixTimeMilliseconds()),
                ("$op", a.Local != null ? System.Text.Json.JsonSerializer.Serialize(a.Local)
                    : a.Receiver != null ? System.Text.Json.JsonSerializer.Serialize(a.Receiver) : null),
            };
            if (a.Id == 0)
            {
                if (a.Created == default) a.Created = DateTimeOffset.UtcNow;
                a.Id = (long)Cmd(_db, _tx, """
                    INSERT INTO accounts(name,email,provider,auth,host,port,security,username,secret,oauth_client_id,oauth_client_secret,enabled,excluded,created,last_success,options)
                    VALUES($n,$e,$p,$au,$h,$po,$s,$u,$sec,$ci,$cs,$en,$ex,$cr,$ls,$op) RETURNING id
                    """, [.. p, ("$cr", a.Created.ToUnixTimeMilliseconds())]).One()!;
            }
            else
            {
                Cmd(_db, _tx, """
                    UPDATE accounts SET name=$n,email=$e,provider=$p,auth=$au,host=$h,port=$po,security=$s,username=$u,secret=$sec,
                      oauth_client_id=$ci,oauth_client_secret=$cs,enabled=$en,excluded=$ex,last_success=$ls,options=$op WHERE id=$id
                    """, [.. p, ("$id", a.Id)]).Run();
            }
            Checkpoint();
            return a.Id;
        }
    }

    public List<Account> GetAccounts()
    {
        lock (_gate)
        {
            var list = new List<Account>();
            using var r = Cmd(_db, _tx, "SELECT id,name,email,provider,auth,host,port,security,username,secret,oauth_client_id,oauth_client_secret,enabled,excluded,created,last_success,options FROM accounts ORDER BY id").ExecuteReader();
            while (r.Read())
            {
                var a = new Account
                {
                    Id = r.GetInt64(0), Name = r.GetString(1), Email = r.GetString(2), Provider = (ProviderKind)r.GetInt32(3),
                    Auth = (AuthKind)r.GetInt32(4), Host = r.GetString(5), Port = r.GetInt32(6), Security = (Security)r.GetInt32(7),
                    UserName = r.GetString(8), ProtectedSecret = r.IsDBNull(9) ? null : (byte[])r[9],
                    OAuthClientId = r.IsDBNull(10) ? null : r.GetString(10), OAuthClientSecret = r.IsDBNull(11) ? null : r.GetString(11),
                    Enabled = r.GetInt32(12) != 0,
                    ExcludedFolders = r.GetString(13).Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList(),
                    Created = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(14)),
                    LastSuccess = r.IsDBNull(15) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(15)),
                };
                // The options column holds the settings of whichever kind of account this is.
                var json = r.IsDBNull(16) ? null : r.GetString(16);
                if (json != null && a.Provider.IsLocal()) a.Local = System.Text.Json.JsonSerializer.Deserialize<LocalSourceOptions>(json);
                else if (json != null && a.Provider == ProviderKind.ForwardReceiver) a.Receiver = System.Text.Json.JsonSerializer.Deserialize<ReceiverOptions>(json);
                list.Add(a);
            }
            return list;
        }
    }

    /// <summary>Disables an account. Its archived mail is kept.</summary>
    public void SetAccountEnabled(long accountId, bool enabled)
    {
        lock (_gate)
        {
            EnsureTx();
            Cmd(_db, _tx, "UPDATE accounts SET enabled=$e WHERE id=$id", ("$e", enabled ? 1 : 0), ("$id", accountId)).Run();
            Checkpoint();
        }
    }

    public Folder UpsertFolder(long accountId, string path, string name, FolderRole role)
    {
        lock (_gate)
        {
            EnsureTx();
            Cmd(_db, _tx, "INSERT INTO folders(account_id,path,name,role) VALUES($a,$p,$n,$r) ON CONFLICT(account_id,path) DO UPDATE SET name=$n, role=$r",
                ("$a", accountId), ("$p", path), ("$n", name), ("$r", (int)role)).Run();
            using var r = Cmd(_db, _tx, "SELECT id,uidvalidity,uidnext,modseq,last_sync FROM folders WHERE account_id=$a AND path=$p",
                ("$a", accountId), ("$p", path)).ExecuteReader();
            r.Read();
            return new Folder
            {
                Id = r.GetInt64(0), AccountId = accountId, Path = path, Name = name, Role = role,
                UidValidity = r.GetInt64(1), UidNext = r.GetInt64(2), HighestModSeq = r.GetInt64(3),
                LastSync = r.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(4)),
            };
        }
    }

    public void SaveFolderState(Folder f)
    {
        lock (_gate)
        {
            EnsureTx();
            Cmd(_db, _tx, "UPDATE folders SET uidvalidity=$v, uidnext=$n, modseq=$m, last_sync=$t WHERE id=$id",
                ("$v", f.UidValidity), ("$n", f.UidNext), ("$m", f.HighestModSeq), ("$t", f.LastSync?.ToUnixTimeMilliseconds()), ("$id", f.Id))
                .Run();
        }
    }

    public List<Folder> GetFolders(long? accountId = null)
    {
        lock (_readGate)
        {
            var list = new List<Folder>();
            using var r = Cmd(_rdb, null, """
                SELECT f.id, f.account_id, f.path, f.name, f.role, f.uidvalidity, f.uidnext, f.modseq, f.last_sync,
                       (SELECT COUNT(*) FROM locations l WHERE l.folder_id=f.id)
                FROM folders f WHERE ($a IS NULL OR f.account_id=$a) ORDER BY f.account_id, f.role=0, f.role, f.path
                """, ("$a", accountId)).ExecuteReader();
            while (r.Read())
                list.Add(new Folder
                {
                    Id = r.GetInt64(0), AccountId = r.GetInt64(1), Path = r.GetString(2), Name = r.GetString(3), Role = (FolderRole)r.GetInt32(4),
                    UidValidity = r.GetInt64(5), UidNext = r.GetInt64(6), HighestModSeq = r.GetInt64(7),
                    LastSync = r.IsDBNull(8) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)),
                    MessageCount = r.GetInt32(9),
                });
            return list;
        }
    }

    // ───────────────────────── reading ─────────────────────────

    public List<MessageSummary> Query(MessageQuery q)
    {
        var s = SearchQuery.Parse(q.Search);
        var where = new List<string>();
        var args = new List<(string, object?)> { ("$lim", q.Limit), ("$off", q.Offset) };
        if (q.AccountId is { } a) { where.Add("m.account_id=$a"); args.Add(("$a", a)); }
        if (q.FolderId is { } f) { where.Add("EXISTS(SELECT 1 FROM locations l WHERE l.message_id=m.id AND l.folder_id=$f)"); args.Add(("$f", f)); }
        if (s.FtsMatch != null) { where.Add("m.id IN (SELECT rowid FROM fts WHERE fts MATCH $q)"); args.Add(("$q", s.FtsMatch)); }
        if (s.HasAttachment) where.Add("m.attachments>0");
        if (s.Before is { } b) { where.Add("m.date<$b"); args.Add(("$b", b.ToUnixTimeMilliseconds())); }
        if (s.After is { } af) { where.Add("m.date>=$af"); args.Add(("$af", af.ToUnixTimeMilliseconds())); }

        var scope = q.FolderId != null ? "AND l.folder_id=$f" : "";
        var deleted = $"NOT EXISTS(SELECT 1 FROM locations l WHERE l.message_id=m.id {scope} AND l.deleted_at IS NULL)";
        if (s.OnlyDeletedOnServer) where.Add(deleted);

        var sql = $"""
            SELECT m.id, m.account_id, m.subject, m.from_name, m.from_addr, m.to_addrs, m.date, m.raw_size, m.stored_size,
                   m.attachments, m.snippet, m.message_id, m.archived,
                   COALESCE((SELECT l.flags FROM locations l WHERE l.message_id=m.id {scope} ORDER BY l.deleted_at IS NOT NULL LIMIT 1), 0),
                   {deleted},
                   m.web_scan=1 AND NOT EXISTS(SELECT 1 FROM message_web mw JOIN web w ON w.id=mw.web_id WHERE mw.message_id=m.id AND w.status<>{(int)WebStatus.Saved})
            FROM messages m
            {(where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "")}
            ORDER BY m.date DESC, m.id DESC LIMIT $lim OFFSET $off
            """;
        lock (_readGate)
        {
            var list = new List<MessageSummary>();
            using var r = Cmd(_rdb, null, sql, args.ToArray()).ExecuteReader();
            while (r.Read())
                list.Add(new MessageSummary
                {
                    Id = r.GetInt64(0), AccountId = r.GetInt64(1), Subject = r.GetString(2), FromName = r.GetString(3),
                    FromAddress = r.GetString(4), To = r.GetString(5), Date = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6)),
                    Size = r.GetInt64(7), StoredSize = r.GetInt64(8), AttachmentCount = r.GetInt32(9), Snippet = r.GetString(10),
                    MessageIdHeader = r.IsDBNull(11) ? null : r.GetString(11),
                    ArchivedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12)),
                    Flags = (MailFlags)r.GetInt32(13), DeletedOnServer = r.GetInt64(14) != 0,
                    FullyArchived = !r.IsDBNull(15) && r.GetInt64(15) != 0,
                });
            return list;
        }
    }

    public int Count(MessageQuery q)
    {
        var copy = new MessageQuery { AccountId = q.AccountId, FolderId = q.FolderId, Search = q.Search, Limit = int.MaxValue };
        return Query(copy).Count; // simple and correct; folder counts use GetFolders
    }

    /// <summary>Returns the original message, byte for byte as the server sent it.</summary>
    public byte[] GetRawMessage(long messageId)
    {
        byte[] skHash, rawHash;
        var parts = new List<(ExtractedPart layout, byte[] hash)>();
        lock (_readGate)
        {
            using (var r = Cmd(_rdb, null, "SELECT skeleton_hash, raw_hash FROM messages WHERE id=$id", ("$id", messageId)).ExecuteReader())
            {
                if (!r.Read()) throw new KeyNotFoundException($"Message {messageId} is not in the archive.");
                skHash = (byte[])r[0];
                rawHash = (byte[])r[1];
            }
            using (var r = Cmd(_rdb, null, "SELECT idx, blob_hash, offset, enc_len, line_len, crlf FROM parts WHERE message_id=$id AND blob_hash IS NOT NULL",
                       ("$id", messageId)).ExecuteReader())
                while (r.Read())
                    parts.Add((new ExtractedPart
                    {
                        Index = r.GetInt32(0), Offset = r.GetInt64(2), EncodedLength = r.GetInt32(3), LineLength = r.GetInt32(4), Crlf = r.GetInt32(5) != 0,
                    }, (byte[])r[1]));
        }
        var skeleton = ReadBlob(skHash);
        var raw = MimeSplitter.Rebuild(skeleton, parts.Select(p => (p.layout, ReadBlob(p.hash))));
        if (!SHA256.HashData(raw).AsSpan().SequenceEqual(rawHash))
            throw new InvalidDataException($"Message {messageId} failed its integrity check.");
        return raw;
    }

    public List<AttachmentInfo> GetAttachments(long messageId)
    {
        lock (_readGate)
        {
            var list = new List<AttachmentInfo>();
            using var r = Cmd(_rdb, null, "SELECT idx, filename, content_type, size, inline, content_id FROM parts WHERE message_id=$id ORDER BY idx",
                ("$id", messageId)).ExecuteReader();
            while (r.Read())
                list.Add(new AttachmentInfo
                {
                    MessageId = messageId, Index = r.GetInt32(0), FileName = r.GetString(1), ContentType = r.GetString(2),
                    Size = r.GetInt64(3), IsInline = r.GetInt32(4) != 0, ContentId = r.IsDBNull(5) ? null : r.GetString(5),
                });
            return list;
        }
    }

    /// <summary>Folder paths (and account) where a message lives, for the preview header.</summary>
    public List<(string account, string folder, bool deleted)> GetLocations(long messageId)
    {
        lock (_readGate)
        {
            var list = new List<(string, string, bool)>();
            using var r = Cmd(_rdb, null, """
                SELECT a.name, f.path, l.deleted_at IS NOT NULL FROM locations l
                JOIN folders f ON f.id=l.folder_id JOIN accounts a ON a.id=f.account_id
                WHERE l.message_id=$id ORDER BY f.role=0, f.role, f.path
                """, ("$id", messageId)).ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.GetInt64(2) != 0));
            return list;
        }
    }

    private byte[] ReadBlob(byte[] hash)
    {
        // Optimize can move data between pack files; a read that raced a move just looks again.
        for (var attempt = 0; ; attempt++)
        {
            try { return ReadBlobOnce(hash); }
            catch (Exception e) when (attempt < 2 && e is FileNotFoundException or IOException) { }
        }
    }

    private byte[] ReadBlobOnce(byte[] hash)
    {
        BlobCodec codec;
        long? dictId, blockId;
        PackRef pr;
        int rlen, blockOff;
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, "SELECT codec, dict_id, pack, offset, clen, rlen, block_id, block_off FROM blobs WHERE hash=$h", ("$h", hash)).ExecuteReader();
            if (!r.Read()) throw new InvalidDataException("A stored blob is missing from the index.");
            codec = (BlobCodec)r.GetInt32(0);
            dictId = r.IsDBNull(1) ? null : r.GetInt64(1);
            pr = new PackRef(r.GetInt32(2), r.GetInt64(3), r.GetInt32(4));
            rlen = r.GetInt32(5);
            blockId = r.IsDBNull(6) ? null : r.GetInt64(6);
            blockOff = r.IsDBNull(7) ? 0 : r.GetInt32(7);
        }
        if (codec == BlobCodec.Block)
        {
            var block = GetBlock(blockId ?? throw new InvalidDataException("A batched blob has no block."));
            if (blockOff + rlen > block.Length) throw new InvalidDataException("A batched blob runs past its block.");
            return block.AsSpan(blockOff, rlen).ToArray();
        }
        var data = _packs.Read(pr);
        return Codec.Decompress(codec, data, rlen, dictId is { } d ? GetDictionary(d) : null);
    }

    private byte[] GetDictionary(long id)
    {
        if (_dicts.TryGetValue(id, out var d)) return d;
        lock (_readGate)
            d = (byte[])Cmd(_rdb, null, "SELECT data FROM dictionaries WHERE id=$id", ("$id", id)).One()!;
        _dicts[id] = d;
        return d;
    }

    public ArchiveStats GetStats()
    {
        lock (_readGate)
        {
            var s = new ArchiveStats();
            using (var r = Cmd(_rdb, null, """
                SELECT (SELECT COUNT(*) FROM messages),
                       (SELECT COALESCE(SUM(m.raw_size),0) FROM locations l JOIN messages m ON m.id=l.message_id),
                       (SELECT COUNT(*) FROM locations) - (SELECT COUNT(*) FROM messages),
                       (SELECT COUNT(*) FROM parts WHERE inline=0),
                       (SELECT COUNT(DISTINCT blob_hash) FROM parts WHERE inline=0),
                       (SELECT COALESCE(SUM(raw_size),0) FROM messages)
                """).ExecuteReader())
            {
                r.Read();
                s.Messages = r.GetInt64(0);
                s.OriginalBytes = r.GetInt64(1);
                s.Duplicates = Math.Max(0, r.GetInt64(2));
                s.Attachments = r.GetInt64(3);
                s.UniqueAttachments = r.GetInt64(4);
                s.UniqueBytes = r.GetInt64(5);
            }
            var dbFile = new FileInfo(Path.Combine(Root, "archive.db"));
            s.StoredBytes = _packs.TotalBytes() + (dbFile.Exists ? dbFile.Length : 0);
            return s;
        }
    }

    /// <summary>Stored bytes per account (packs are shared, so this sums each account's messages).</summary>
    public Dictionary<long, long> GetStoredBytesByAccount()
    {
        lock (_readGate)
        {
            var map = new Dictionary<long, long>();
            using var r = Cmd(_rdb, null, "SELECT account_id, SUM(stored_size) FROM messages GROUP BY account_id").ExecuteReader();
            while (r.Read()) map[r.GetInt64(0)] = r.GetInt64(1);
            return map;
        }
    }

    /// <summary>Re-reads every message and checks it against its hash. Returns the ids that failed.</summary>
    public List<long> Verify(IProgress<(int done, int total)>? progress = null, CancellationToken ct = default)
    {
        List<long> ids;
        lock (_readGate)
        {
            ids = new List<long>();
            using var r = Cmd(_rdb, null, "SELECT id FROM messages ORDER BY id").ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt64(0));
        }
        var bad = new List<long>();
        for (var i = 0; i < ids.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try { GetRawMessage(ids[i]); }
            catch (Exception) { bad.Add(ids[i]); }
            if (i % 100 == 0) progress?.Report((i, ids.Count));
        }
        progress?.Report((ids.Count, ids.Count));
        return bad;
    }

    // ───────────────────────── backup runs ─────────────────────────

    public long BeginRun(RunTrigger trigger)
    {
        lock (_gate)
        {
            Checkpoint();
            return (long)Cmd(_db, null, "INSERT INTO runs(started, trigger, status) VALUES($s,$t,0) RETURNING id",
                ("$s", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("$t", (int)trigger)).One()!;
        }
    }

    public void SaveRun(BackupRun run)
    {
        lock (_gate)
        {
            Checkpoint();
            Cmd(_db, null, """
                UPDATE runs SET finished=$f, status=$st, new_count=$n, updated_count=$u, deleted_count=$d, errors=$e,
                  bytes_down=$bd, bytes_written=$bw, log=$log WHERE id=$id
                """,
                ("$f", run.Finished?.ToUnixTimeMilliseconds()), ("$st", (int)run.Status), ("$n", run.NewMessages),
                ("$u", run.UpdatedMessages), ("$d", run.DeletedOnServer), ("$e", run.Errors), ("$bd", run.BytesDownloaded),
                ("$bw", run.BytesWritten), ("$log", run.Log), ("$id", run.Id)).Run();
        }
    }

    public void SaveRunAccount(long runId, long accountId, RunStatus status, long newCount, string? error, DateTimeOffset? started, DateTimeOffset? finished)
    {
        lock (_gate)
        {
            Checkpoint();
            Cmd(_db, null, """
                INSERT INTO run_accounts(run_id, account_id, status, new_count, error, started, finished) VALUES($r,$a,$s,$n,$e,$st,$f)
                ON CONFLICT(run_id, account_id) DO UPDATE SET status=$s, new_count=$n, error=$e, started=COALESCE($st, started), finished=$f
                """,
                ("$r", runId), ("$a", accountId), ("$s", (int)status), ("$n", newCount), ("$e", error),
                ("$st", started?.ToUnixTimeMilliseconds()), ("$f", finished?.ToUnixTimeMilliseconds())).Run();
        }
    }

    public List<BackupRun> GetRuns(int limit = 100)
    {
        lock (_readGate)
        {
            var list = new List<BackupRun>();
            using var r = Cmd(_rdb, null, "SELECT id, started, finished, trigger, status, new_count, updated_count, deleted_count, errors, bytes_down, bytes_written, log FROM runs ORDER BY id DESC LIMIT $l",
                ("$l", limit)).ExecuteReader();
            while (r.Read())
                list.Add(new BackupRun
                {
                    Id = r.GetInt64(0), Started = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1)),
                    Finished = r.IsDBNull(2) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)),
                    Trigger = (RunTrigger)r.GetInt32(3), Status = (RunStatus)r.GetInt32(4), NewMessages = r.GetInt64(5),
                    UpdatedMessages = r.GetInt64(6), DeletedOnServer = r.GetInt64(7), Errors = r.GetInt32(8),
                    BytesDownloaded = r.GetInt64(9), BytesWritten = r.GetInt64(10), Log = r.GetString(11),
                });
            return list;
        }
    }

    /// <summary>New messages archived per local day, most recent last.</summary>
    public List<(DateOnly day, int count)> GetDailyArchived(int days)
    {
        var from = DateTimeOffset.Now.Date.AddDays(-(days - 1));
        var counts = new Dictionary<DateOnly, int>();
        lock (_readGate)
        {
            using var r = Cmd(_rdb, null, "SELECT archived FROM messages WHERE archived >= $f", ("$f", new DateTimeOffset(from).ToUnixTimeMilliseconds())).ExecuteReader();
            while (r.Read())
            {
                var d = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)).LocalDateTime);
                counts[d] = counts.GetValueOrDefault(d) + 1;
            }
        }
        return Enumerable.Range(0, days).Select(i => DateOnly.FromDateTime(from.AddDays(i))).Select(d => (d, counts.GetValueOrDefault(d))).ToList();
    }

    // ───────────────────────── helpers ─────────────────────────

    private static SqliteCommand Cmd(SqliteConnection c, SqliteTransaction? tx, string sql, params (string name, object? value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (n, v) in args)
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    private static void Exec(SqliteConnection c, SqliteTransaction? tx, string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, tx, sql, args);
        cmd.Run();
    }

    /// <summary>Test hook: flushes pack data but abandons the index transaction, like a power cut.</summary>
    internal void SimulateCrash()
    {
        lock (_gate)
        {
            _packs.Flush();
            _tx?.Rollback();
            _tx = null;
        }
        Dispose();
    }

    public void Dispose()
    {
        Checkpoint();
        _packs.Dispose();
        _rdb.Dispose();
        _db.Dispose();
        SqliteConnection.ClearAllPools();
    }
}

internal static class SqliteCommandExtensions
{
    public static int Run(this SqliteCommand c) { using (c) return c.ExecuteNonQuery(); }
    public static object? One(this SqliteCommand c) { using (c) return c.ExecuteScalar(); }
}
