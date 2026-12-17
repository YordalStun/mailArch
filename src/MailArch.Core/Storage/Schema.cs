namespace MailArch.Core.Storage;

internal static class Schema
{
    public const int Version = 4;

    public const string Sql = """
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);

        CREATE TABLE IF NOT EXISTS accounts(
            id INTEGER PRIMARY KEY,
            name TEXT NOT NULL, email TEXT NOT NULL,
            provider INTEGER NOT NULL, auth INTEGER NOT NULL,
            host TEXT NOT NULL DEFAULT '', port INTEGER NOT NULL DEFAULT 0, security INTEGER NOT NULL DEFAULT 0,
            username TEXT NOT NULL DEFAULT '', secret BLOB,
            oauth_client_id TEXT, oauth_client_secret TEXT,
            enabled INTEGER NOT NULL DEFAULT 1, excluded TEXT NOT NULL DEFAULT '',
            created INTEGER NOT NULL, last_success INTEGER);

        CREATE TABLE IF NOT EXISTS folders(
            id INTEGER PRIMARY KEY,
            account_id INTEGER NOT NULL REFERENCES accounts(id),
            path TEXT NOT NULL, name TEXT NOT NULL, role INTEGER NOT NULL DEFAULT 0,
            uidvalidity INTEGER NOT NULL DEFAULT 0, uidnext INTEGER NOT NULL DEFAULT 0,
            modseq INTEGER NOT NULL DEFAULT 0, last_sync INTEGER,
            UNIQUE(account_id, path));

        CREATE TABLE IF NOT EXISTS dictionaries(
            id INTEGER PRIMARY KEY, account_id INTEGER NOT NULL,
            data BLOB NOT NULL, samples INTEGER NOT NULL, created INTEGER NOT NULL);

        -- Content addressed storage. hash = SHA-256 of the uncompressed bytes.
        -- kind: 0 message skeleton, 1 attachment (decoded binary)
        CREATE TABLE IF NOT EXISTS blobs(
            hash BLOB PRIMARY KEY, kind INTEGER NOT NULL, codec INTEGER NOT NULL, dict_id INTEGER,
            pack INTEGER NOT NULL, offset INTEGER NOT NULL, clen INTEGER NOT NULL, rlen INTEGER NOT NULL
        ) WITHOUT ROWID;

        -- One row per distinct message per account (raw_hash = SHA-256 of the original bytes).
        CREATE TABLE IF NOT EXISTS messages(
            id INTEGER PRIMARY KEY,
            account_id INTEGER NOT NULL,
            raw_hash BLOB NOT NULL, skeleton_hash BLOB NOT NULL,
            raw_size INTEGER NOT NULL, stored_size INTEGER NOT NULL,
            message_id TEXT, subject TEXT NOT NULL DEFAULT '',
            from_name TEXT NOT NULL DEFAULT '', from_addr TEXT NOT NULL DEFAULT '',
            to_addrs TEXT NOT NULL DEFAULT '', date INTEGER NOT NULL DEFAULT 0,
            attachments INTEGER NOT NULL DEFAULT 0, snippet TEXT NOT NULL DEFAULT '',
            archived INTEGER NOT NULL,
            UNIQUE(account_id, raw_hash));
        CREATE INDEX IF NOT EXISTS ix_messages_date ON messages(date DESC);
        CREATE INDEX IF NOT EXISTS ix_messages_account_date ON messages(account_id, date DESC);

        -- Attachments and inline images. Extracted ones carry the layout needed to rebuild the message.
        CREATE TABLE IF NOT EXISTS parts(
            message_id INTEGER NOT NULL, idx INTEGER NOT NULL,
            filename TEXT NOT NULL, content_type TEXT NOT NULL, size INTEGER NOT NULL,
            inline INTEGER NOT NULL, content_id TEXT,
            blob_hash BLOB, offset INTEGER, enc_len INTEGER, line_len INTEGER, crlf INTEGER,
            PRIMARY KEY(message_id, idx)) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_parts_blob ON parts(blob_hash);

        -- Where a message lives on the server. A message in 3 Gmail labels has 3 locations.
        -- remote_key is the POP3 UIDL; IMAP uses (uidvalidity, uid).
        CREATE TABLE IF NOT EXISTS locations(
            id INTEGER PRIMARY KEY,
            message_id INTEGER NOT NULL, folder_id INTEGER NOT NULL,
            uidvalidity INTEGER NOT NULL DEFAULT 0, uid INTEGER NOT NULL DEFAULT 0, remote_key TEXT,
            flags INTEGER NOT NULL DEFAULT 0, labels TEXT,
            deleted_at INTEGER, first_seen INTEGER NOT NULL, last_seen INTEGER NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_loc_uid ON locations(folder_id, uidvalidity, uid) WHERE remote_key IS NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_loc_key ON locations(folder_id, remote_key) WHERE remote_key IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_loc_msg ON locations(message_id);

        CREATE TABLE IF NOT EXISTS runs(
            id INTEGER PRIMARY KEY, started INTEGER NOT NULL, finished INTEGER,
            trigger INTEGER NOT NULL, status INTEGER NOT NULL,
            new_count INTEGER NOT NULL DEFAULT 0, updated_count INTEGER NOT NULL DEFAULT 0,
            deleted_count INTEGER NOT NULL DEFAULT 0, errors INTEGER NOT NULL DEFAULT 0,
            bytes_down INTEGER NOT NULL DEFAULT 0, bytes_written INTEGER NOT NULL DEFAULT 0,
            log TEXT NOT NULL DEFAULT '');

        CREATE TABLE IF NOT EXISTS run_accounts(
            run_id INTEGER NOT NULL, account_id INTEGER NOT NULL,
            status INTEGER NOT NULL, new_count INTEGER NOT NULL DEFAULT 0,
            error TEXT, started INTEGER, finished INTEGER,
            PRIMARY KEY(run_id, account_id));

        -- Batches of message text compressed together (see MailArchive.Optimize). Blobs with codec 3
        -- live inside one: block_id names it, block_off is where they start once it is decompressed.
        CREATE TABLE IF NOT EXISTS blocks(
            id INTEGER PRIMARY KEY, account_id INTEGER, pack INTEGER NOT NULL, offset INTEGER NOT NULL,
            clen INTEGER NOT NULL, rlen INTEGER NOT NULL, created INTEGER NOT NULL);

        -- Web content saved with emails (images they show, pages they link to). One row per address.
        -- status: 0 waiting, 1 saved, 2 failed for good, 3 skipped.
        CREATE TABLE IF NOT EXISTS web(
            id INTEGER PRIMARY KEY, url TEXT NOT NULL UNIQUE, kind INTEGER NOT NULL, status INTEGER NOT NULL DEFAULT 0,
            not_before INTEGER NOT NULL DEFAULT 0, attempts INTEGER NOT NULL DEFAULT 0, next_try INTEGER NOT NULL DEFAULT 0,
            captured INTEGER, final_url TEXT, title TEXT, content_type TEXT, blob_hash BLOB, shot_hash BLOB,
            size INTEGER NOT NULL DEFAULT 0, note TEXT);
        CREATE INDEX IF NOT EXISTS web_queue ON web(status, kind, next_try);
        CREATE TABLE IF NOT EXISTS message_web(
            message_id INTEGER NOT NULL, web_id INTEGER NOT NULL, PRIMARY KEY(message_id, web_id)) WITHOUT ROWID;

        CREATE VIRTUAL TABLE IF NOT EXISTS fts USING fts5(
            subject, sender, recipients, body, files,
            content='', contentless_delete=1, tokenize='unicode61 remove_diacritics 2');
        """;
}
