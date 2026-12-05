using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace S3Sharp.Storage.Metadata;

/// <summary>
/// SQLite-backed implementation of <see cref="IMetadataStore"/>.
/// </summary>
/// <remarks>
/// Writes are submitted to <see cref="MetaWriter"/> as <see cref="MetaWriteAction"/>s so a burst of
/// concurrent requests costs few transactions. Reads open their own connection, which is cheap
/// because the database runs in WAL mode and the pool is disabled.
/// </remarks>
public sealed partial class MetadataStore : IMetadataStore, IAsyncDisposable
{
    private const int MaxPageSize = 1000;

    private const string ObjectColumns =
        "bucket, key, version_id, is_latest, is_delete_marker, size, etag, last_modified_ms, " +
        "content_type, storage_class, metadata_json, owner_id, blob_path";

    // Continuation tokens carry the kind of the last emitted entry so the next scan can skip a
    // whole common-prefix group rather than landing inside it again.
    private const char KeyToken = 'K';
    private const char PrefixToken = 'P';

    private readonly MetadataDatabase _database;
    private readonly MetaWriter _writer;
    private int _disposed;

    public MetadataStore(MetadataDatabase database, MetaWriterOptions? writerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(database);

        _database = database;
        _writer = new MetaWriter(database, writerOptions);
    }

    public async Task CreateBucketAsync(BucketRecord bucket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket.Name);
        if (!Enum.IsDefined(bucket.Versioning))
        {
            throw new ArgumentOutOfRangeException(nameof(bucket), "Unknown bucket versioning state.");
        }

        await _writer.EnqueueAsync(
            context =>
            {
                if (BucketExists(context.Connection, context.Transaction, bucket.Name))
                {
                    throw new MetadataConflictException($"Bucket '{bucket.Name}' already exists.");
                }

                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    INSERT INTO bucket (name, owner_id, created_at_ms, versioning, object_lock_enabled)
                    VALUES ($name, $owner_id, $created_at_ms, $versioning, $object_lock_enabled)
                    """;
                command.Parameters.AddWithValue("$name", bucket.Name);
                command.Parameters.AddWithValue("$owner_id", bucket.OwnerId);
                command.Parameters.AddWithValue("$created_at_ms", bucket.CreatedAtMs);
                command.Parameters.AddWithValue("$versioning", bucket.Versioning.ToString());
                command.Parameters.AddWithValue("$object_lock_enabled", bucket.ObjectLockEnabled ? 1 : 0);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public async Task<BucketRecord?> FindBucketAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name, owner_id, created_at_ms, versioning, object_lock_enabled " +
            "FROM bucket WHERE name = $name";
        command.Parameters.AddWithValue("$name", name);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBucket(reader) : null;
    }

    public Task<IReadOnlyList<BucketRecord>> ListBucketsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT name, owner_id, created_at_ms, versioning, object_lock_enabled " +
            "FROM bucket ORDER BY name";

        using var reader = command.ExecuteReader();
        var buckets = new List<BucketRecord>();
        while (reader.Read())
        {
            buckets.Add(ReadBucket(reader));
        }

        return Task.FromResult<IReadOnlyList<BucketRecord>>(buckets);
    }

    public async Task DeleteBucketAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        await _writer.EnqueueAsync(
            context =>
            {
                if (!BucketExists(context.Connection, context.Transaction, name))
                {
                    throw new MetadataNotFoundException($"Bucket '{name}' does not exist.");
                }

                if (HasRows(context.Connection, context.Transaction, "object", name))
                {
                    throw new MetadataConflictException($"Bucket '{name}' is not empty.");
                }

                if (HasRows(context.Connection, context.Transaction, "multipart_upload", name))
                {
                    throw new MetadataConflictException($"Bucket '{name}' has in-progress multipart uploads.");
                }

                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText = "DELETE FROM bucket WHERE name = $name";
                command.Parameters.AddWithValue("$name", name);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public async Task PutObjectAsync(ObjectRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.Bucket);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.Key);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.VersionId);

        await _writer.EnqueueAsync(
            context =>
            {
                if (!BucketExists(context.Connection, context.Transaction, record.Bucket))
                {
                    throw new MetadataNotFoundException($"Bucket '{record.Bucket}' does not exist.");
                }

                if (record.IsLatest)
                {
                    ClearLatest(context.Connection, context.Transaction, record.Bucket, record.Key);
                }

                InsertObject(context.Connection, context.Transaction, record);
            },
            cancellationToken);
    }

    public Task<ObjectRecord?> FindObjectAsync(
        string bucket,
        string key,
        string? versionId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {ObjectColumns} FROM object WHERE bucket = $bucket AND key = $key";
        command.Parameters.AddWithValue("$bucket", bucket);
        AddBlob(command, "$key", S3KeyCodec.Encode(key));

        if (versionId is null)
        {
            command.CommandText += " AND is_latest = 1";
        }
        else
        {
            command.CommandText += " AND version_id = $version_id";
            command.Parameters.AddWithValue("$version_id", versionId);
        }

        using var reader = command.ExecuteReader();
        return Task.FromResult(reader.Read() ? ReadObject(reader) : null);
    }

    public async Task<bool> DeleteObjectVersionAsync(
        string bucket,
        string key,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);

        var deleted = false;
        await _writer.EnqueueAsync(
            context =>
            {
                long? isLatest;
                using (var check = context.Connection.CreateCommand())
                {
                    check.Transaction = context.Transaction;
                    check.CommandText =
                        "SELECT is_latest FROM object " +
                        "WHERE bucket = $bucket AND key = $key AND version_id = $version_id";
                    check.Parameters.AddWithValue("$bucket", bucket);
                    AddBlob(check, "$key", S3KeyCodec.Encode(key));
                    check.Parameters.AddWithValue("$version_id", versionId);
                    isLatest = check.ExecuteScalar() is { } value
                        ? Convert.ToInt64(value, CultureInfo.InvariantCulture)
                        : null;
                }

                if (isLatest is null)
                {
                    return;
                }

                using (var delete = context.Connection.CreateCommand())
                {
                    delete.Transaction = context.Transaction;
                    delete.CommandText =
                        "DELETE FROM object " +
                        "WHERE bucket = $bucket AND key = $key AND version_id = $version_id";
                    delete.Parameters.AddWithValue("$bucket", bucket);
                    AddBlob(delete, "$key", S3KeyCodec.Encode(key));
                    delete.Parameters.AddWithValue("$version_id", versionId);
                    delete.ExecuteNonQuery();
                }

                if (isLatest != 0)
                {
                    using var promote = context.Connection.CreateCommand();
                    promote.Transaction = context.Transaction;
                    promote.CommandText =
                        """
                        UPDATE object SET is_latest = 1
                        WHERE bucket = $bucket AND key = $key AND version_id = (
                            SELECT version_id FROM object
                            WHERE bucket = $bucket AND key = $key
                            ORDER BY last_modified_ms DESC, version_id DESC
                            LIMIT 1)
                        """;
                    promote.Parameters.AddWithValue("$bucket", bucket);
                    AddBlob(promote, "$key", S3KeyCodec.Encode(key));
                    promote.ExecuteNonQuery();
                }

                deleted = true;
            },
            cancellationToken);

        return deleted;
    }

    public Task<ObjectListing> ListObjectsAsync(
        string bucket,
        ListObjectsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        options ??= new ListObjectsOptions();

        var prefix = options.Prefix ?? string.Empty;
        var delimiter = options.Delimiter ?? string.Empty;
        var maxKeys = options.MaxKeys;
        if (maxKeys < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                maxKeys,
                "MaxKeys must not be negative.");
        }

        if (maxKeys > MaxPageSize)
        {
            maxKeys = MaxPageSize;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var prefixBytes = prefix.Length == 0 ? Array.Empty<byte>() : S3KeyCodec.Encode(prefix);
        var upper = prefixBytes.Length == 0 ? null : NextAfterPrefix(prefixBytes);

        using var connection = _database.OpenConnection();
        if (!BucketExists(connection, null, bucket))
        {
            throw new MetadataNotFoundException($"Bucket '{bucket}' does not exist.");
        }

        if (maxKeys == 0)
        {
            return Task.FromResult(new ObjectListing(
                Array.Empty<ObjectRecord>(),
                Array.Empty<string>(),
                IsTruncated: false,
                NextContinuationToken: null));
        }

        var lower = prefixBytes;
        if (options.ContinuationToken is { } token)
        {
            var (kind, value) = DecodeToken(token);
            var valueBytes = S3KeyCodec.Encode(value);
            lower = kind == KeyToken ? AppendByte(valueBytes, 0) : NextAfterPrefix(valueBytes) ?? prefixBytes;
        }
        else if (options.StartAfter is { } startAfter)
        {
            lower = AppendByte(S3KeyCodec.Encode(startAfter), 0);
        }

        if (Compare(lower, prefixBytes) < 0)
        {
            lower = prefixBytes;
        }

        var objects = new List<ObjectRecord>();
        var commonPrefixes = new List<string>();
        var count = 0;
        var lastKind = '\0';
        string? lastValue = null;
        byte[]? resumeLower = null;
        string? previousPrefix = null;

        using (var command = CreateListCommand(connection, bucket, lower, upper))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var record = ReadObject(reader);

                if (delimiter.Length > 0)
                {
                    var remainder = record.Key.AsSpan(prefix.Length);
                    var index = remainder.IndexOf(delimiter, StringComparison.Ordinal);
                    if (index >= 0)
                    {
                        // Keys under one common prefix are contiguous, so only the first of the
                        // group is emitted and the rest fall through to `continue`.
                        var boundary = prefix.Length + index + delimiter.Length;
                        var commonPrefix = record.Key[..boundary];
                        if (!string.Equals(commonPrefix, previousPrefix, StringComparison.Ordinal))
                        {
                            previousPrefix = commonPrefix;
                            commonPrefixes.Add(commonPrefix);
                            count++;
                            lastKind = PrefixToken;
                            lastValue = commonPrefix;
                            resumeLower = NextAfterPrefix(S3KeyCodec.Encode(commonPrefix));

                            if (count == maxKeys)
                            {
                                break;
                            }
                        }

                        continue;
                    }
                }

                objects.Add(record);
                count++;
                lastKind = KeyToken;
                lastValue = record.Key;
                resumeLower = AppendByte(S3KeyCodec.Encode(record.Key), 0);

                if (count == maxKeys)
                {
                    break;
                }
            }
        }

        // resumeLower is null only when a prefix ends in 0xFF bytes, which valid UTF-8 never does.
        var truncated = count == maxKeys
            && resumeLower is not null
            && HasMoreObjects(connection, bucket, resumeLower, upper);

        return Task.FromResult(new ObjectListing(
            objects,
            commonPrefixes,
            truncated,
            truncated ? EncodeToken(lastKind, lastValue!) : null));
    }

    /// <summary>
    /// Serves a <c>ListObjects</c> (v1) page. The marker is either a key the
    /// caller picked, which resumes strictly after that key, or the marker this
    /// method itself returned for the previous page. The second form has to be
    /// understood too: a page that ends inside a common prefix resumes past the
    /// whole prefix, which a plain key comparison cannot express.
    /// </summary>
    public Task<ObjectListing> ListObjectsV1Async(
        string bucket,
        string? prefix,
        string? delimiter,
        int maxKeys,
        string? marker,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);

        var options = !string.IsNullOrEmpty(marker) && TryDecodeMarker(marker)
            ? new ListObjectsOptions(
                Prefix: prefix,
                Delimiter: delimiter,
                MaxKeys: maxKeys,
                ContinuationToken: marker)
            : new ListObjectsOptions(
                Prefix: prefix,
                Delimiter: delimiter,
                MaxKeys: maxKeys,
                StartAfter: string.IsNullOrEmpty(marker) ? null : marker);

        return ListObjectsAsync(bucket, options, cancellationToken);
    }

    public Task<IReadOnlyList<ObjectRecord>> ListObjectVersionsAsync(
        string bucket,
        string? prefix = null,
        int maxKeys = 1000,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bucket);
        if (maxKeys < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxKeys), maxKeys, "MaxKeys must not be negative.");
        }

        if (maxKeys > MaxPageSize)
        {
            maxKeys = MaxPageSize;
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        if (!BucketExists(connection, null, bucket))
        {
            throw new MetadataNotFoundException($"Bucket '{bucket}' does not exist.");
        }

        if (maxKeys == 0)
        {
            return Task.FromResult<IReadOnlyList<ObjectRecord>>(Array.Empty<ObjectRecord>());
        }

        var prefixBytes = string.IsNullOrEmpty(prefix) ? Array.Empty<byte>() : S3KeyCodec.Encode(prefix);
        var upper = prefixBytes.Length == 0 ? null : NextAfterPrefix(prefixBytes);

        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {ObjectColumns} FROM object " +
            "WHERE bucket = $bucket AND key >= $lower" +
            (upper is null ? string.Empty : " AND key < $upper") +
            " ORDER BY key, is_latest DESC, last_modified_ms DESC, version_id DESC LIMIT $limit";
        command.Parameters.AddWithValue("$bucket", bucket);
        AddBlob(command, "$lower", prefixBytes);
        if (upper is not null)
        {
            AddBlob(command, "$upper", upper);
        }

        command.Parameters.AddWithValue("$limit", maxKeys);

        using var reader = command.ExecuteReader();
        var versions = new List<ObjectRecord>();
        while (reader.Read())
        {
            versions.Add(ReadObject(reader));
        }

        return Task.FromResult<IReadOnlyList<ObjectRecord>>(versions);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _writer.DisposeAsync().ConfigureAwait(false);
    }

    private static SqliteCommand CreateListCommand(
        SqliteConnection connection,
        string bucket,
        byte[] lower,
        byte[]? upper)
    {
        var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {ObjectColumns} FROM object " +
            "WHERE bucket = $bucket AND is_latest = 1 AND is_delete_marker = 0 AND key >= $lower" +
            (upper is null ? string.Empty : " AND key < $upper") +
            " ORDER BY key";
        command.Parameters.AddWithValue("$bucket", bucket);
        AddBlob(command, "$lower", lower);
        if (upper is not null)
        {
            AddBlob(command, "$upper", upper);
        }

        return command;
    }

    private static bool HasMoreObjects(SqliteConnection connection, string bucket, byte[] lower, byte[]? upper)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT 1 FROM object " +
            "WHERE bucket = $bucket AND is_latest = 1 AND is_delete_marker = 0 AND key >= $lower" +
            (upper is null ? string.Empty : " AND key < $upper") +
            " LIMIT 1";
        command.Parameters.AddWithValue("$bucket", bucket);
        AddBlob(command, "$lower", lower);
        if (upper is not null)
        {
            AddBlob(command, "$upper", upper);
        }

        return command.ExecuteScalar() is not null;
    }

    private static bool BucketExists(SqliteConnection connection, SqliteTransaction? transaction, string name)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM bucket WHERE name = $name";
        command.Parameters.AddWithValue("$name", name);
        return command.ExecuteScalar() is not null;
    }

    private static bool HasRows(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string bucket)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        // Table names are compile-time constants, never caller input.
        command.CommandText = $"SELECT 1 FROM {table} WHERE bucket = $bucket LIMIT 1";
        command.Parameters.AddWithValue("$bucket", bucket);
        return command.ExecuteScalar() is not null;
    }

    private static void ClearLatest(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string bucket,
        string key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "UPDATE object SET is_latest = 0 WHERE bucket = $bucket AND key = $key AND is_latest = 1";
        command.Parameters.AddWithValue("$bucket", bucket);
        AddBlob(command, "$key", S3KeyCodec.Encode(key));
        command.ExecuteNonQuery();
    }

    private static void InsertObject(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ObjectRecord record)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO object (
                bucket, key, version_id, is_latest, is_delete_marker, size, etag,
                last_modified_ms, content_type, storage_class, metadata_json, owner_id, blob_path)
            VALUES (
                $bucket, $key, $version_id, $is_latest, $is_delete_marker, $size, $etag,
                $last_modified_ms, $content_type, $storage_class, $metadata_json, $owner_id, $blob_path)
            """;
        command.Parameters.AddWithValue("$bucket", record.Bucket);
        AddBlob(command, "$key", S3KeyCodec.Encode(record.Key));
        command.Parameters.AddWithValue("$version_id", record.VersionId);
        command.Parameters.AddWithValue("$is_latest", record.IsLatest ? 1 : 0);
        command.Parameters.AddWithValue("$is_delete_marker", record.IsDeleteMarker ? 1 : 0);
        command.Parameters.AddWithValue("$size", record.Size);
        command.Parameters.AddWithValue("$etag", record.ETag);
        command.Parameters.AddWithValue("$last_modified_ms", record.LastModifiedMs);
        command.Parameters.AddWithValue("$content_type", (object?)record.ContentType ?? DBNull.Value);
        command.Parameters.AddWithValue("$storage_class", record.StorageClass);
        command.Parameters.AddWithValue("$metadata_json", record.MetadataJson);
        command.Parameters.AddWithValue("$owner_id", record.OwnerId);
        command.Parameters.AddWithValue("$blob_path", (object?)record.BlobPath ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static void AddBlob(SqliteCommand command, string name, byte[] value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.SqliteType = SqliteType.Blob;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static BucketRecord ReadBucket(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetInt64(2),
            Enum.Parse<BucketVersioning>(reader.GetString(3)),
            reader.GetInt64(4) != 0);

    private static ObjectRecord ReadObject(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            S3KeyCodec.Decode(reader.GetFieldValue<byte[]>(1)),
            reader.GetString(2),
            reader.GetInt64(3) != 0,
            reader.GetInt64(4) != 0,
            reader.GetInt64(5),
            reader.GetString(6),
            reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetString(9),
            reader.GetString(10),
            reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12));

    private static byte[] AppendByte(byte[] value, byte suffix)
    {
        var result = new byte[value.Length + 1];
        value.CopyTo(result, 0);
        result[^1] = suffix;
        return result;
    }

    /// <summary>The smallest byte string greater than every string that starts with <paramref name="value"/>.</summary>
    private static byte[]? NextAfterPrefix(byte[] value)
    {
        for (var index = value.Length - 1; index >= 0; index--)
        {
            if (value[index] == byte.MaxValue)
            {
                continue;
            }

            var result = new byte[index + 1];
            Array.Copy(value, result, index + 1);
            result[index]++;
            return result;
        }

        return null;
    }

    private static int Compare(byte[] left, byte[] right)
    {
        var length = Math.Min(left.Length, right.Length);
        for (var index = 0; index < length; index++)
        {
            if (left[index] != right[index])
            {
                return left[index] < right[index] ? -1 : 1;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    private static string EncodeToken(char kind, string value)
    {
        var valueBytes = S3KeyCodec.Encode(value);
        var payload = new byte[valueBytes.Length + 1];
        payload[0] = (byte)kind;
        valueBytes.CopyTo(payload, 1);

        return Convert.ToBase64String(payload)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static bool TryDecodeMarker(string marker)
    {
        try
        {
            DecodeToken(marker);
            return true;
        }
        catch (MetadataTokenException)
        {
            return false;
        }
    }

    private static (char Kind, string Value) DecodeToken(string token)
    {
        try
        {
            var text = token.Replace('-', '+').Replace('_', '/');
            text = text.PadRight(text.Length + ((4 - text.Length % 4) % 4), '=');
            var payload = Convert.FromBase64String(text);
            if (payload.Length == 0 || (payload[0] != KeyToken && payload[0] != PrefixToken))
            {
                throw new MetadataTokenException("The continuation token is not valid.");
            }

            return ((char)payload[0], S3KeyCodec.Decode(payload.AsSpan(1)));
        }
        catch (FormatException exception)
        {
            throw new MetadataTokenException("The continuation token is not valid.", exception);
        }
        catch (DecoderFallbackException exception)
        {
            throw new MetadataTokenException("The continuation token is not valid.", exception);
        }
    }
}
