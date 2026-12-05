using Microsoft.Data.Sqlite;

namespace S3Sharp.Storage.Metadata;

public sealed partial class MetadataStore
{
    private const string AccessKeyColumns =
        "access_key_id, secret_access_key, status, is_root, description, created_at_ms, expires_at_ms";

    private const string StsColumns =
        "session_token, access_key_id, secret_access_key, parent_access_key_id, " +
        "created_at_ms, expires_at_ms, policy_json";

    public async Task PutAccessKeyAsync(
        AccessKeyRecord key,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.AccessKeyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.SecretAccessKey);
        if (!Enum.IsDefined(key.Status))
        {
            throw new ArgumentOutOfRangeException(nameof(key), "Unknown access key status.");
        }

        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    INSERT INTO access_key (
                        access_key_id, secret_access_key, status, is_root, description,
                        created_at_ms, expires_at_ms)
                    VALUES (
                        $access_key_id, $secret_access_key, $status, $is_root, $description,
                        $created_at_ms, $expires_at_ms)
                    ON CONFLICT (access_key_id) DO UPDATE SET
                        secret_access_key = excluded.secret_access_key,
                        status = excluded.status,
                        is_root = excluded.is_root,
                        description = excluded.description,
                        expires_at_ms = excluded.expires_at_ms
                    """;
                command.Parameters.AddWithValue("$access_key_id", key.AccessKeyId);
                command.Parameters.AddWithValue("$secret_access_key", key.SecretAccessKey);
                command.Parameters.AddWithValue("$status", key.Status.ToString());
                command.Parameters.AddWithValue("$is_root", key.IsRoot ? 1 : 0);
                command.Parameters.AddWithValue("$description", (object?)key.Description ?? DBNull.Value);
                command.Parameters.AddWithValue("$created_at_ms", key.CreatedAtMs);
                command.Parameters.AddWithValue("$expires_at_ms", (object?)key.ExpiresAtMs ?? DBNull.Value);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public Task<AccessKeyRecord?> FindAccessKeyAsync(
        string accessKeyId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessKeyId);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {AccessKeyColumns} FROM access_key WHERE access_key_id = $access_key_id";
        command.Parameters.AddWithValue("$access_key_id", accessKeyId);

        using var reader = command.ExecuteReader();
        return Task.FromResult(reader.Read() ? ReadAccessKey(reader) : null);
    }

    public Task<IReadOnlyList<AccessKeyRecord>> ListAccessKeysAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {AccessKeyColumns} FROM access_key ORDER BY access_key_id";

        using var reader = command.ExecuteReader();
        var keys = new List<AccessKeyRecord>();
        while (reader.Read())
        {
            keys.Add(ReadAccessKey(reader));
        }

        return Task.FromResult<IReadOnlyList<AccessKeyRecord>>(keys);
    }

    public async Task<bool> DeleteAccessKeyAsync(
        string accessKeyId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessKeyId);

        var deleted = false;
        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText = "DELETE FROM access_key WHERE access_key_id = $access_key_id";
                command.Parameters.AddWithValue("$access_key_id", accessKeyId);
                deleted = command.ExecuteNonQuery() > 0;
            },
            cancellationToken);

        return deleted;
    }

    public async Task CreateStsSessionAsync(
        StsSessionRecord session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.SessionToken);

        await _writer.EnqueueAsync(
            context =>
            {
                if (ReadStsRow(context.Connection, context.Transaction, session.SessionToken) is not null)
                {
                    throw new MetadataConflictException(
                        $"Session token '{session.SessionToken}' already exists.");
                }

                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    $"""
                    INSERT INTO sts_session ({StsColumns})
                    VALUES (
                        $session_token, $access_key_id, $secret_access_key, $parent_access_key_id,
                        $created_at_ms, $expires_at_ms, $policy_json)
                    """;
                command.Parameters.AddWithValue("$session_token", session.SessionToken);
                command.Parameters.AddWithValue("$access_key_id", session.AccessKeyId);
                command.Parameters.AddWithValue("$secret_access_key", session.SecretAccessKey);
                command.Parameters.AddWithValue("$parent_access_key_id", session.ParentAccessKeyId);
                command.Parameters.AddWithValue("$created_at_ms", session.CreatedAtMs);
                command.Parameters.AddWithValue("$expires_at_ms", session.ExpiresAtMs);
                command.Parameters.AddWithValue("$policy_json", (object?)session.PolicyJson ?? DBNull.Value);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public Task<StsSessionRecord?> FindStsSessionAsync(
        string sessionToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionToken);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        return Task.FromResult(ReadStsRow(connection, null, sessionToken));
    }

    /// <summary>
    /// Deletes one session by its token. The data plane resolves the token on
    /// every request, so the next request with it fails with <c>InvalidToken</c>
    /// immediately; nothing else has to be invalidated.
    /// </summary>
    public async Task<bool> DeleteStsSessionAsync(
        string sessionToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionToken);

        var deleted = false;
        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText = "DELETE FROM sts_session WHERE session_token = $session_token";
                command.Parameters.AddWithValue("$session_token", sessionToken);
                deleted = command.ExecuteNonQuery() > 0;
            },
            cancellationToken);

        return deleted;
    }

    public async Task<int> DeleteExpiredStsSessionsAsync(
        long nowMs,
        CancellationToken cancellationToken = default)
    {
        var deleted = 0;
        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText = "DELETE FROM sts_session WHERE expires_at_ms <= $now_ms";
                command.Parameters.AddWithValue("$now_ms", nowMs);
                deleted = command.ExecuteNonQuery();
            },
            cancellationToken);

        return deleted;
    }

    private static StsSessionRecord? ReadStsRow(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sessionToken)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"SELECT {StsColumns} FROM sts_session WHERE session_token = $session_token";
        command.Parameters.AddWithValue("$session_token", sessionToken);

        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new StsSessionRecord(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.IsDBNull(6) ? null : reader.GetString(6))
            : null;
    }

    private static AccessKeyRecord ReadAccessKey(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            Enum.Parse<AccessKeyStatus>(reader.GetString(2)),
            reader.GetInt64(3) != 0,
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt64(5),
            reader.IsDBNull(6) ? null : reader.GetInt64(6));
}
