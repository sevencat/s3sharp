using System.Globalization;
using Microsoft.Data.Sqlite;

namespace S3Sharp.Storage.Metadata;

/// <summary>Applies <see cref="MetadataSchema"/> upgrades keyed by <c>PRAGMA user_version</c>.</summary>
internal static class MetadataMigrator
{
    /// <summary>
    /// Migrates <paramref name="connection"/> to <see cref="MetadataSchema.Version"/> and returns the
    /// final version. A database written by a newer build is rejected instead of being downgraded.
    /// </summary>
    public static int Migrate(SqliteConnection connection)
    {
        var version = ReadVersion(connection);
        if (version > MetadataSchema.Version)
        {
            throw new MetadataSchemaException(
                $"The metadata database is at schema version {version}, but this build supports at most {MetadataSchema.Version}.");
        }

        while (version < MetadataSchema.Version)
        {
            var next = version + 1;
            var statements = MetadataSchema.StatementsFor(version);

            // BEGIN IMMEDIATE takes the write lock up front so a concurrent migrator cannot
            // interleave a half-applied upgrade.
            using var transaction = connection.BeginTransaction(deferred: false);
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                foreach (var statement in statements)
                {
                    command.CommandText = statement;
                    command.ExecuteNonQuery();
                }

                command.CommandText = $"PRAGMA user_version = {next.ToString(CultureInfo.InvariantCulture)}";
                command.ExecuteNonQuery();
            }

            transaction.Commit();
            version = next;
        }

        return version;
    }

    public static int ReadVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
