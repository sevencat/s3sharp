using System.Globalization;
using Microsoft.Data.Sqlite;

namespace S3Sharp.Storage.Metadata;

/// <summary>
/// Owns the metadata SQLite file: connection settings, schema version, and migrations.
/// </summary>
/// <remarks>
/// Every connection runs with <c>journal_mode=WAL</c> and <c>synchronous=FULL</c>: group commits
/// amortise the fsync cost, and FULL is what makes a killed process leave a consistent database
/// rather than a WAL tail that loses the last acknowledged commit.
/// </remarks>
public sealed class MetadataDatabase
{
    private const int BusyTimeoutMilliseconds = 5000;

    private readonly string _connectionString;

    public MetadataDatabase(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        Path = System.IO.Path.GetFullPath(path);
        var directory = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            // Group commit keeps one connection open; short-lived readers get a clean open each
            // time. Disabling the pool also means a deleted temp file leaves no lingering handle.
            Pooling = false,
            ForeignKeys = true,
        }.ToString();
    }

    /// <summary>The absolute path of the database file.</summary>
    public string Path { get; }

    /// <summary>The connection string used for every connection this instance opens.</summary>
    public string ConnectionString => _connectionString;

    /// <summary>Opens a connection with the database's PRAGMAs applied.</summary>
    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            Configure(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Applies pending migrations and returns the resulting schema version.</summary>
    public int Migrate()
    {
        using var connection = OpenConnection();
        return MetadataMigrator.Migrate(connection);
    }

    /// <summary>Reads <c>PRAGMA user_version</c> without applying any migration.</summary>
    public int ReadSchemaVersion()
    {
        using var connection = OpenConnection();
        return MetadataMigrator.ReadVersion(connection);
    }

    private static void Configure(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            $"""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = FULL;
            PRAGMA busy_timeout = {BusyTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture)};
            """;
        command.ExecuteNonQuery();
    }
}
