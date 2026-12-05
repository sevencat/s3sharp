namespace S3Sharp.Storage.Metadata;

/// <summary>
/// Versioned DDL for the metadata database. Each migration is a list of statements applied inside
/// one transaction, with <c>PRAGMA user_version</c> as the version marker.
/// </summary>
public static class MetadataSchema
{
    /// <summary>The schema version this build writes and expects.</summary>
    public const int Version = 2;

    private static readonly string[][] Migrations =
    {
        // 0 -> 1: initial schema.
        new[]
        {
            """
            CREATE TABLE bucket (
                name TEXT NOT NULL PRIMARY KEY,
                owner_id TEXT NOT NULL,
                created_at_ms INTEGER NOT NULL,
                versioning TEXT NOT NULL DEFAULT 'Off'
                    CHECK (versioning IN ('Off', 'Enabled', 'Suspended')),
                object_lock_enabled INTEGER NOT NULL DEFAULT 0
                    CHECK (object_lock_enabled IN (0, 1))
            ) STRICT
            """,

            // Keys are stored as UTF-8 bytes so SQLite's memcmp ordering matches S3's
            // byte-wise key ordering. The primary key doubles as the ListObjectsV2 scan order.
            """
            CREATE TABLE object (
                bucket TEXT NOT NULL,
                key BLOB NOT NULL,
                version_id TEXT NOT NULL,
                is_latest INTEGER NOT NULL CHECK (is_latest IN (0, 1)),
                is_delete_marker INTEGER NOT NULL DEFAULT 0
                    CHECK (is_delete_marker IN (0, 1)),
                size INTEGER NOT NULL,
                etag TEXT NOT NULL,
                last_modified_ms INTEGER NOT NULL,
                content_type TEXT,
                storage_class TEXT NOT NULL DEFAULT 'STANDARD',
                metadata_json TEXT NOT NULL DEFAULT '{}',
                owner_id TEXT NOT NULL,
                blob_path TEXT,
                PRIMARY KEY (bucket, key, version_id),
                -- Bucket deletion must first remove every version; RESTRICT turns a missing
                -- emptiness check into a loud failure instead of leaving orphaned rows.
                FOREIGN KEY (bucket) REFERENCES bucket (name) ON DELETE RESTRICT
            ) STRICT, WITHOUT ROWID
            """,

            // At most one current version per key; also the covering order for latest-only listings.
            """
            CREATE UNIQUE INDEX ux_object_latest ON object (bucket, key) WHERE is_latest = 1
            """,

            """
            CREATE TABLE multipart_upload (
                upload_id TEXT NOT NULL PRIMARY KEY,
                bucket TEXT NOT NULL,
                key BLOB NOT NULL,
                initiated_at_ms INTEGER NOT NULL,
                owner_id TEXT NOT NULL,
                content_type TEXT,
                storage_class TEXT NOT NULL DEFAULT 'STANDARD',
                metadata_json TEXT NOT NULL DEFAULT '{}',
                checksum_algorithm TEXT,
                FOREIGN KEY (bucket) REFERENCES bucket (name) ON DELETE CASCADE
            ) STRICT
            """,

            """
            CREATE INDEX ix_multipart_upload_bucket ON multipart_upload (bucket, key)
            """,

            """
            CREATE TABLE multipart_part (
                upload_id TEXT NOT NULL,
                part_number INTEGER NOT NULL CHECK (part_number BETWEEN 1 AND 10000),
                etag TEXT NOT NULL,
                size INTEGER NOT NULL,
                last_modified_ms INTEGER NOT NULL,
                checksum TEXT,
                PRIMARY KEY (upload_id, part_number),
                FOREIGN KEY (upload_id) REFERENCES multipart_upload (upload_id) ON DELETE CASCADE
            ) STRICT, WITHOUT ROWID
            """,

            """
            CREATE TABLE access_key (
                access_key_id TEXT NOT NULL PRIMARY KEY,
                secret_access_key TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'Enabled'
                    CHECK (status IN ('Enabled', 'Disabled')),
                is_root INTEGER NOT NULL DEFAULT 0 CHECK (is_root IN (0, 1)),
                description TEXT,
                created_at_ms INTEGER NOT NULL,
                expires_at_ms INTEGER
            ) STRICT
            """,

            """
            CREATE TABLE sts_session (
                session_token TEXT NOT NULL PRIMARY KEY,
                access_key_id TEXT NOT NULL,
                secret_access_key TEXT NOT NULL,
                parent_access_key_id TEXT NOT NULL,
                created_at_ms INTEGER NOT NULL,
                expires_at_ms INTEGER NOT NULL,
                policy_json TEXT
            ) STRICT
            """,

            """
            CREATE INDEX ix_sts_session_expiry ON sts_session (expires_at_ms)
            """,

            """
            CREATE TABLE bucket_policy (
                bucket TEXT NOT NULL PRIMARY KEY,
                document TEXT NOT NULL,
                updated_at_ms INTEGER NOT NULL,
                FOREIGN KEY (bucket) REFERENCES bucket (name) ON DELETE CASCADE
            ) STRICT
            """,

            """
            CREATE TABLE lifecycle_rule (
                bucket TEXT NOT NULL,
                rule_id TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('Enabled', 'Disabled')),
                filter_prefix TEXT NOT NULL DEFAULT '',
                expiration_days INTEGER,
                document TEXT NOT NULL,
                updated_at_ms INTEGER NOT NULL,
                PRIMARY KEY (bucket, rule_id),
                FOREIGN KEY (bucket) REFERENCES bucket (name) ON DELETE CASCADE
            ) STRICT, WITHOUT ROWID
            """,

            """
            CREATE TABLE audit_event (
                id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                occurred_at_ms INTEGER NOT NULL,
                actor TEXT,
                action TEXT NOT NULL,
                bucket TEXT,
                key BLOB,
                status_code INTEGER,
                remote_address TEXT,
                detail_json TEXT
            ) STRICT
            """,

            """
            CREATE INDEX ix_audit_event_time ON audit_event (occurred_at_ms)
            """,

            """
            CREATE TABLE setting (
                name TEXT NOT NULL PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at_ms INTEGER NOT NULL
            ) STRICT, WITHOUT ROWID
            """
        },

        // 1 -> 2: reserved. The background repair queue that used to live here was
        // removed; the version number stays so databases written by earlier builds
        // remain readable.
        Array.Empty<string>()
    };

    /// <summary>The statements that upgrade <paramref name="currentVersion"/> by one.</summary>
    internal static IReadOnlyList<string> StatementsFor(int currentVersion)
    {
        if (currentVersion < 0 || currentVersion >= Migrations.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(currentVersion));
        }

        return Migrations[currentVersion];
    }
}
