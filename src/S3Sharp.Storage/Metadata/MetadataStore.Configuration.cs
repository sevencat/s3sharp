using System.Globalization;
using Microsoft.Data.Sqlite;

namespace S3Sharp.Storage.Metadata;

public sealed partial class MetadataStore
{
    private const string AuditColumns =
        "id, occurred_at_ms, actor, action, bucket, key, status_code, remote_address, detail_json";

    public async Task PutBucketPolicyAsync(
        BucketPolicyRecord policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.Bucket);
        ArgumentNullException.ThrowIfNull(policy.Document);

        await _writer.EnqueueAsync(
            context =>
            {
                if (!BucketExists(context.Connection, context.Transaction, policy.Bucket))
                {
                    throw new MetadataNotFoundException($"Bucket '{policy.Bucket}' does not exist.");
                }

                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    INSERT INTO bucket_policy (bucket, document, updated_at_ms)
                    VALUES ($bucket, $document, $updated_at_ms)
                    ON CONFLICT (bucket) DO UPDATE SET
                        document = excluded.document,
                        updated_at_ms = excluded.updated_at_ms
                    """;
                command.Parameters.AddWithValue("$bucket", policy.Bucket);
                command.Parameters.AddWithValue("$document", policy.Document);
                command.Parameters.AddWithValue("$updated_at_ms", policy.UpdatedAtMs);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public Task<BucketPolicyRecord?> FindBucketPolicyAsync(
        string bucket,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT bucket, document, updated_at_ms FROM bucket_policy WHERE bucket = $bucket";
        command.Parameters.AddWithValue("$bucket", bucket);

        using var reader = command.ExecuteReader();
        return Task.FromResult(
            reader.Read() ? new BucketPolicyRecord(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)) : null);
    }

    public async Task<bool> DeleteBucketPolicyAsync(
        string bucket,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);

        var deleted = false;
        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText = "DELETE FROM bucket_policy WHERE bucket = $bucket";
                command.Parameters.AddWithValue("$bucket", bucket);
                deleted = command.ExecuteNonQuery() > 0;
            },
            cancellationToken);

        return deleted;
    }

    public async Task PutLifecycleRuleAsync(
        LifecycleRuleRecord rule,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.Bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.RuleId);
        ArgumentNullException.ThrowIfNull(rule.FilterPrefix);
        ArgumentNullException.ThrowIfNull(rule.Document);
        if (rule.ExpirationDays is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rule), "Expiration days must be positive.");
        }

        await _writer.EnqueueAsync(
            context =>
            {
                if (!BucketExists(context.Connection, context.Transaction, rule.Bucket))
                {
                    throw new MetadataNotFoundException($"Bucket '{rule.Bucket}' does not exist.");
                }

                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    INSERT INTO lifecycle_rule (
                        bucket, rule_id, status, filter_prefix, expiration_days, document, updated_at_ms)
                    VALUES (
                        $bucket, $rule_id, $status, $filter_prefix, $expiration_days, $document, $updated_at_ms)
                    ON CONFLICT (bucket, rule_id) DO UPDATE SET
                        status = excluded.status,
                        filter_prefix = excluded.filter_prefix,
                        expiration_days = excluded.expiration_days,
                        document = excluded.document,
                        updated_at_ms = excluded.updated_at_ms
                    """;
                command.Parameters.AddWithValue("$bucket", rule.Bucket);
                command.Parameters.AddWithValue("$rule_id", rule.RuleId);
                command.Parameters.AddWithValue("$status", rule.Enabled ? "Enabled" : "Disabled");
                command.Parameters.AddWithValue("$filter_prefix", rule.FilterPrefix);
                command.Parameters.AddWithValue(
                    "$expiration_days",
                    (object?)rule.ExpirationDays ?? DBNull.Value);
                command.Parameters.AddWithValue("$document", rule.Document);
                command.Parameters.AddWithValue("$updated_at_ms", rule.UpdatedAtMs);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<LifecycleRuleRecord>> ListLifecycleRulesAsync(
        string bucket,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        if (!BucketExists(connection, null, bucket))
        {
            throw new MetadataNotFoundException($"Bucket '{bucket}' does not exist.");
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT bucket, rule_id, status, filter_prefix, expiration_days, document, updated_at_ms " +
            "FROM lifecycle_rule WHERE bucket = $bucket ORDER BY rule_id";
        command.Parameters.AddWithValue("$bucket", bucket);

        using var reader = command.ExecuteReader();
        var rules = new List<LifecycleRuleRecord>();
        while (reader.Read())
        {
            rules.Add(new LifecycleRuleRecord(
                reader.GetString(0),
                reader.GetString(1),
                string.Equals(reader.GetString(2), "Enabled", StringComparison.Ordinal),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.GetString(5),
                reader.GetInt64(6)));
        }

        return Task.FromResult<IReadOnlyList<LifecycleRuleRecord>>(rules);
    }

    public async Task<bool> DeleteLifecycleRuleAsync(
        string bucket,
        string ruleId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);

        var deleted = false;
        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    "DELETE FROM lifecycle_rule WHERE bucket = $bucket AND rule_id = $rule_id";
                command.Parameters.AddWithValue("$bucket", bucket);
                command.Parameters.AddWithValue("$rule_id", ruleId);
                deleted = command.ExecuteNonQuery() > 0;
            },
            cancellationToken);

        return deleted;
    }

    public async Task ReplaceLifecycleRulesAsync(
        string bucket,
        IReadOnlyList<LifecycleRuleRecord> rules,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentNullException.ThrowIfNull(rules);

        foreach (var rule in rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            if (!string.Equals(rule.Bucket, bucket, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Every rule must belong to bucket '{bucket}', but one names '{rule.Bucket}'.",
                    nameof(rules));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(rule.RuleId);
            ArgumentNullException.ThrowIfNull(rule.FilterPrefix);
            ArgumentNullException.ThrowIfNull(rule.Document);
            if (rule.ExpirationDays is <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rules), "Expiration days must be positive.");
            }
        }

        await _writer.EnqueueAsync(
            context =>
            {
                if (!BucketExists(context.Connection, context.Transaction, bucket))
                {
                    throw new MetadataNotFoundException($"Bucket '{bucket}' does not exist.");
                }

                using (var delete = context.Connection.CreateCommand())
                {
                    delete.Transaction = context.Transaction;
                    delete.CommandText = "DELETE FROM lifecycle_rule WHERE bucket = $bucket";
                    delete.Parameters.AddWithValue("$bucket", bucket);
                    delete.ExecuteNonQuery();
                }

                using var insert = context.Connection.CreateCommand();
                insert.Transaction = context.Transaction;
                insert.CommandText =
                    """
                    INSERT INTO lifecycle_rule (
                        bucket, rule_id, status, filter_prefix, expiration_days, document, updated_at_ms)
                    VALUES (
                        $bucket, $rule_id, $status, $filter_prefix, $expiration_days, $document, $updated_at_ms)
                    """;
                insert.Parameters.AddWithValue("$bucket", bucket);
                var ruleId = insert.Parameters.Add("$rule_id", SqliteType.Text);
                var status = insert.Parameters.Add("$status", SqliteType.Text);
                var filterPrefix = insert.Parameters.Add("$filter_prefix", SqliteType.Text);
                var expirationDays = insert.Parameters.Add("$expiration_days", SqliteType.Integer);
                var document = insert.Parameters.Add("$document", SqliteType.Text);
                var updatedAtMs = insert.Parameters.Add("$updated_at_ms", SqliteType.Integer);

                foreach (var rule in rules)
                {
                    ruleId.Value = rule.RuleId;
                    status.Value = rule.Enabled ? "Enabled" : "Disabled";
                    filterPrefix.Value = rule.FilterPrefix;
                    expirationDays.Value = (object?)rule.ExpirationDays ?? DBNull.Value;
                    document.Value = rule.Document;
                    updatedAtMs.Value = rule.UpdatedAtMs;
                    insert.ExecuteNonQuery();
                }
            },
            cancellationToken);
    }

    public async Task SetSettingAsync(
        string name,
        string value,
        long updatedAtMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);

        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    INSERT INTO setting (name, value, updated_at_ms)
                    VALUES ($name, $value, $updated_at_ms)
                    ON CONFLICT (name) DO UPDATE SET
                        value = excluded.value,
                        updated_at_ms = excluded.updated_at_ms
                    """;
                command.Parameters.AddWithValue("$name", name);
                command.Parameters.AddWithValue("$value", value);
                command.Parameters.AddWithValue("$updated_at_ms", updatedAtMs);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public Task<string?> GetSettingAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM setting WHERE name = $name";
        command.Parameters.AddWithValue("$name", name);
        return Task.FromResult(command.ExecuteScalar() as string);
    }

    public Task<IReadOnlyList<SettingRecord>> ListSettingsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, value, updated_at_ms FROM setting ORDER BY name";

        using var reader = command.ExecuteReader();
        var settings = new List<SettingRecord>();
        while (reader.Read())
        {
            settings.Add(new SettingRecord(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        }

        return Task.FromResult<IReadOnlyList<SettingRecord>>(settings);
    }

    public async Task<bool> DeleteSettingAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var deleted = false;
        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText = "DELETE FROM setting WHERE name = $name";
                command.Parameters.AddWithValue("$name", name);
                deleted = command.ExecuteNonQuery() > 0;
            },
            cancellationToken);

        return deleted;
    }

    public async Task<long> AppendAuditEventAsync(
        AuditEventRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.Action);

        long id = 0;
        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    INSERT INTO audit_event (
                        occurred_at_ms, actor, action, bucket, key, status_code, remote_address, detail_json)
                    VALUES (
                        $occurred_at_ms, $actor, $action, $bucket, $key, $status_code, $remote_address, $detail_json)
                    RETURNING id
                    """;
                command.Parameters.AddWithValue("$occurred_at_ms", record.OccurredAtMs);
                command.Parameters.AddWithValue("$actor", (object?)record.Actor ?? DBNull.Value);
                command.Parameters.AddWithValue("$action", record.Action);
                command.Parameters.AddWithValue("$bucket", (object?)record.Bucket ?? DBNull.Value);
                command.Parameters.AddWithValue(
                    "$key",
                    record.Key is null ? DBNull.Value : S3KeyCodec.Encode(record.Key));
                command.Parameters.AddWithValue("$status_code", (object?)record.StatusCode ?? DBNull.Value);
                command.Parameters.AddWithValue(
                    "$remote_address",
                    (object?)record.RemoteAddress ?? DBNull.Value);
                command.Parameters.AddWithValue("$detail_json", (object?)record.DetailJson ?? DBNull.Value);
                id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            },
            cancellationToken);

        return id;
    }

    public Task<IReadOnlyList<AuditEventRecord>> ListAuditEventsAsync(
        long fromMs,
        long toMs,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Limit must be positive.");
        }

        if (toMs < fromMs)
        {
            throw new ArgumentOutOfRangeException(nameof(toMs), "The range end must not precede its start.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {AuditColumns} FROM audit_event " +
            "WHERE occurred_at_ms >= $from_ms AND occurred_at_ms < $to_ms " +
            "ORDER BY occurred_at_ms, id LIMIT $limit";
        command.Parameters.AddWithValue("$from_ms", fromMs);
        command.Parameters.AddWithValue("$to_ms", toMs);
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        var events = new List<AuditEventRecord>();
        while (reader.Read())
        {
            events.Add(ReadAuditEvent(reader));
        }

        return Task.FromResult<IReadOnlyList<AuditEventRecord>>(events);
    }

    public Task<IReadOnlyList<AuditEventRecord>> ListAuditEventsDescendingAsync(
        long beforeMs,
        long beforeId,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Limit must be positive.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {AuditColumns} FROM audit_event " +
            "WHERE occurred_at_ms < $before_ms " +
            "   OR (occurred_at_ms = $before_ms AND id < $before_id) " +
            "ORDER BY occurred_at_ms DESC, id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$before_ms", beforeMs);
        command.Parameters.AddWithValue("$before_id", beforeId);
        command.Parameters.AddWithValue("$limit", limit);

        using var reader = command.ExecuteReader();
        var events = new List<AuditEventRecord>();
        while (reader.Read())
        {
            events.Add(ReadAuditEvent(reader));
        }

        return Task.FromResult<IReadOnlyList<AuditEventRecord>>(events);
    }

    public async Task<int> TrimAuditEventsAsync(
        long beforeMs,
        int keepAtLeast,
        CancellationToken cancellationToken = default)
    {
        if (keepAtLeast < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(keepAtLeast), keepAtLeast, "The minimum must not be negative.");
        }

        var deleted = 0;
        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    DELETE FROM audit_event
                    WHERE occurred_at_ms < $before_ms
                      AND id NOT IN (
                          SELECT id FROM audit_event
                          ORDER BY occurred_at_ms DESC, id DESC
                          LIMIT $keep_at_least)
                    """;
                command.Parameters.AddWithValue("$before_ms", beforeMs);
                command.Parameters.AddWithValue("$keep_at_least", keepAtLeast);
                deleted = command.ExecuteNonQuery();
            },
            cancellationToken);

        return deleted;
    }

    private static AuditEventRecord ReadAuditEvent(SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : S3KeyCodec.Decode(reader.GetFieldValue<byte[]>(5)),
            reader.IsDBNull(6) ? null : reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8));
}
