using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Metadata;

public sealed class MetadataDatabaseTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-metadata-" + Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "metadata.db");

    public void Dispose()
    {
        // Windows can briefly hold the WAL side files after the last handle closes.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(20);
            }
        }
    }

    [Fact]
    public void Constructor_ResolvesAndCreatesTheParentDirectory()
    {
        var database = new MetadataDatabase(DatabasePath);

        Assert.Equal(Path.GetFullPath(DatabasePath), database.Path);
        Assert.True(Directory.Exists(_directory));

        database.Migrate();
        Assert.True(File.Exists(DatabasePath));
    }

    [Fact]
    public void Constructor_RejectsBlankPaths()
    {
        Assert.Throws<ArgumentException>(() => new MetadataDatabase(" "));
        Assert.Throws<ArgumentException>(() => new MetadataDatabase(string.Empty));
    }

    [Fact]
    public void ReadSchemaVersion_OnAnUninitialisedDatabase_IsZero()
    {
        var database = new MetadataDatabase(DatabasePath);

        Assert.Equal(0, database.ReadSchemaVersion());
    }

    [Fact]
    public void Migrate_AppliesTheCurrentSchemaExactlyOnce()
    {
        var database = new MetadataDatabase(DatabasePath);

        Assert.Equal(MetadataSchema.Version, database.Migrate());
        Assert.Equal(MetadataSchema.Version, database.ReadSchemaVersion());

        // A second call is a no-op rather than a re-run of the DDL.
        Assert.Equal(MetadataSchema.Version, database.Migrate());
        Assert.Equal(MetadataSchema.Version, database.ReadSchemaVersion());
    }

    [Fact]
    public void Migrate_PreservesRowsWrittenByAnEarlierRun()
    {
        var database = new MetadataDatabase(DatabasePath);
        database.Migrate();

        using (var connection = database.OpenConnection())
        {
            InsertBucket(connection, "photos");
        }

        Assert.Equal(MetadataSchema.Version, database.Migrate());

        using (var connection = database.OpenConnection())
        {
            Assert.Equal(1L, ScalarLong(connection, "SELECT count(*) FROM bucket"));
            Assert.Equal("photos", ScalarString(connection, "SELECT name FROM bucket"));
        }
    }

    [Fact]
    public void Migrate_RejectsADatabaseWrittenByANewerBuild()
    {
        var database = new MetadataDatabase(DatabasePath);
        database.Migrate();

        using (var connection = database.OpenConnection())
        {
            Execute(connection, "PRAGMA user_version = 99");
        }

        var exception = Assert.Throws<MetadataSchemaException>(() => database.Migrate());
        Assert.Contains("99", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OpenConnection_ConfiguresDurabilityPragmas()
    {
        var database = new MetadataDatabase(DatabasePath);
        database.Migrate();

        using var connection = database.OpenConnection();

        Assert.Equal("wal", ScalarString(connection, "PRAGMA journal_mode"));
        // synchronous=2 is FULL; it is what keeps an acknowledged commit on disk.
        Assert.Equal(2L, ScalarLong(connection, "PRAGMA synchronous"));
        Assert.Equal(1L, ScalarLong(connection, "PRAGMA foreign_keys"));
        Assert.Equal(5000L, ScalarLong(connection, "PRAGMA busy_timeout"));
    }

    [Fact]
    public void Migrate_CreatesEveryTableAndIndex()
    {
        var database = new MetadataDatabase(DatabasePath);
        database.Migrate();

        using var connection = database.OpenConnection();

        Assert.Equal(
            new[]
            {
                "access_key",
                "audit_event",
                "bucket",
                "bucket_policy",
                "ix_audit_event_time",
                "ix_multipart_upload_bucket",
                "ix_sts_session_expiry",
                "lifecycle_rule",
                "multipart_part",
                "multipart_upload",
                "object",
                "setting",
                "sts_session",
                "ux_object_latest",
            },
            ReadSchemaObjectNames(connection));
    }

    [Fact]
    public void ObjectTable_KeepsAtMostOneLatestVersionPerKey()
    {
        var database = new MetadataDatabase(DatabasePath);
        database.Migrate();

        using var connection = database.OpenConnection();
        InsertBucket(connection, "photos");
        InsertObject(connection, "photos", "cat.jpg", "v1", isLatest: true);

        Assert.Throws<SqliteException>(
            () => InsertObject(connection, "photos", "cat.jpg", "v2", isLatest: true));

        // Superseded versions may coexist with the single latest row.
        InsertObject(connection, "photos", "cat.jpg", "v2", isLatest: false);
        Assert.Equal(2L, ScalarLong(connection, "SELECT count(*) FROM object"));
    }

    [Fact]
    public void ObjectTable_OrdersKeysByTheirUtf8Bytes()
    {
        var database = new MetadataDatabase(DatabasePath);
        database.Migrate();

        using var connection = database.OpenConnection();
        InsertBucket(connection, "photos");

        // Deliberately not insertion order; ASCII, slash, space and a multi-byte BMP letter.
        var keys = new[] { "b", "é", "aa", "a/b", "a b", "a", "B" };
        foreach (var key in keys)
        {
            InsertObject(connection, "photos", key, "v1", isLatest: false);
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key FROM object WHERE bucket = 'photos' ORDER BY key";
        using var reader = command.ExecuteReader();
        var ordered = new List<string>();
        while (reader.Read())
        {
            ordered.Add(Encoding.UTF8.GetString((byte[])reader.GetValue(0)));
        }

        Assert.Equal(new[] { "B", "a", "a b", "a/b", "aa", "b", "é" }, ordered);
    }

    [Fact]
    public void BucketTable_RejectsUnknownVersioningStates()
    {
        var database = new MetadataDatabase(DatabasePath);
        database.Migrate();

        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO bucket (name, owner_id, created_at_ms, versioning) VALUES ('photos', 'owner', 0, 'Bogus')";

        Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
    }

    [Fact]
    public void ForeignKeys_BlockDeletingANonEmptyBucketAndCascadeUploads()
    {
        var database = new MetadataDatabase(DatabasePath);
        database.Migrate();

        using var connection = database.OpenConnection();
        InsertBucket(connection, "photos");
        InsertObject(connection, "photos", "cat.jpg", "v1", isLatest: true);

        Assert.Throws<SqliteException>(
            () => Execute(connection, "DELETE FROM bucket WHERE name = 'photos'"));

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO multipart_upload (upload_id, bucket, key, initiated_at_ms, owner_id)
                VALUES ('upload-1', 'photos', $key, 0, 'owner')
                """;
            command.Parameters.AddWithValue("$key", Encoding.UTF8.GetBytes("dog.jpg"));
            command.ExecuteNonQuery();
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO multipart_part (upload_id, part_number, etag, size, last_modified_ms)
                VALUES ('upload-1', 1, 'etag', 5, 0)
                """;
            command.ExecuteNonQuery();
        }

        Execute(connection, "DELETE FROM object WHERE bucket = 'photos'");
        Execute(connection, "DELETE FROM bucket WHERE name = 'photos'");

        Assert.Equal(0L, ScalarLong(connection, "SELECT count(*) FROM multipart_upload"));
        Assert.Equal(0L, ScalarLong(connection, "SELECT count(*) FROM multipart_part"));
    }

    private static void InsertBucket(SqliteConnection connection, string name)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO bucket (name, owner_id, created_at_ms) VALUES ($name, 'owner', 0)";
        command.Parameters.AddWithValue("$name", name);
        command.ExecuteNonQuery();
    }

    private static void InsertObject(
        SqliteConnection connection,
        string bucket,
        string key,
        string versionId,
        bool isLatest)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO object (bucket, key, version_id, is_latest, size, etag, last_modified_ms, owner_id)
            VALUES ($bucket, $key, $versionId, $isLatest, 0, 'etag', 0, 'owner')
            """;
        command.Parameters.AddWithValue("$bucket", bucket);
        command.Parameters.AddWithValue("$key", Encoding.UTF8.GetBytes(key));
        command.Parameters.AddWithValue("$versionId", versionId);
        command.Parameters.AddWithValue("$isLatest", isLatest ? 1 : 0);
        command.ExecuteNonQuery();
    }

    private static string[] ReadSchemaObjectNames(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY name";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names.ToArray();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string ScalarString(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
