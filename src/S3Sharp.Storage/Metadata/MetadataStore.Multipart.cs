using Microsoft.Data.Sqlite;

namespace S3Sharp.Storage.Metadata;

public sealed partial class MetadataStore
{
    private const string UploadColumns =
        "upload_id, bucket, key, initiated_at_ms, owner_id, content_type, storage_class, " +
        "metadata_json, checksum_algorithm";

    private const string PartColumns =
        "upload_id, part_number, etag, size, last_modified_ms, checksum";

    public async Task CreateMultipartUploadAsync(
        MultipartUploadRecord upload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        ArgumentException.ThrowIfNullOrWhiteSpace(upload.UploadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(upload.Bucket);
        ArgumentNullException.ThrowIfNull(upload.Key);

        await _writer.EnqueueAsync(
            context =>
            {
                if (!BucketExists(context.Connection, context.Transaction, upload.Bucket))
                {
                    throw new MetadataNotFoundException($"Bucket '{upload.Bucket}' does not exist.");
                }

                if (ReadUploadRow(context.Connection, context.Transaction, upload.UploadId) is not null)
                {
                    throw new MetadataConflictException($"Upload '{upload.UploadId}' already exists.");
                }

                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    INSERT INTO multipart_upload (
                        upload_id, bucket, key, initiated_at_ms, owner_id, content_type,
                        storage_class, metadata_json, checksum_algorithm)
                    VALUES (
                        $upload_id, $bucket, $key, $initiated_at_ms, $owner_id, $content_type,
                        $storage_class, $metadata_json, $checksum_algorithm)
                    """;
                command.Parameters.AddWithValue("$upload_id", upload.UploadId);
                command.Parameters.AddWithValue("$bucket", upload.Bucket);
                AddBlob(command, "$key", S3KeyCodec.Encode(upload.Key));
                command.Parameters.AddWithValue("$initiated_at_ms", upload.InitiatedAtMs);
                command.Parameters.AddWithValue("$owner_id", upload.OwnerId);
                command.Parameters.AddWithValue("$content_type", (object?)upload.ContentType ?? DBNull.Value);
                command.Parameters.AddWithValue("$storage_class", upload.StorageClass);
                command.Parameters.AddWithValue("$metadata_json", upload.MetadataJson);
                command.Parameters.AddWithValue(
                    "$checksum_algorithm",
                    (object?)upload.ChecksumAlgorithm ?? DBNull.Value);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public Task<MultipartUploadRecord?> FindMultipartUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        return Task.FromResult(ReadUploadRow(connection, null, uploadId));
    }

    public Task<IReadOnlyList<MultipartUploadRecord>> ListMultipartUploadsAsync(
        string bucket,
        string? prefix = null,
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
        command.CommandText = $"SELECT {UploadColumns} FROM multipart_upload WHERE bucket = $bucket";

        var hasPrefix = !string.IsNullOrEmpty(prefix);
        if (hasPrefix)
        {
            var prefixBytes = S3KeyCodec.Encode(prefix!);
            command.CommandText += " AND key >= $lower";
            AddBlob(command, "$lower", prefixBytes);

            var upper = NextAfterPrefix(prefixBytes);
            if (upper is not null)
            {
                command.CommandText += " AND key < $upper";
                AddBlob(command, "$upper", upper);
            }
        }

        command.CommandText += " ORDER BY key, upload_id";
        command.Parameters.AddWithValue("$bucket", bucket);

        using var reader = command.ExecuteReader();
        var uploads = new List<MultipartUploadRecord>();
        while (reader.Read())
        {
            uploads.Add(ReadUpload(reader));
        }

        return Task.FromResult<IReadOnlyList<MultipartUploadRecord>>(uploads);
    }

    public async Task PutMultipartPartAsync(
        MultipartPartRecord part,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentException.ThrowIfNullOrWhiteSpace(part.UploadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(part.ETag);
        if (part.PartNumber is < 1 or > 10000)
        {
            throw new ArgumentOutOfRangeException(nameof(part), "Part numbers range from 1 to 10000.");
        }

        await _writer.EnqueueAsync(
            context =>
            {
                if (ReadUploadRow(context.Connection, context.Transaction, part.UploadId) is null)
                {
                    throw new MetadataNotFoundException($"Upload '{part.UploadId}' does not exist.");
                }

                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText =
                    """
                    INSERT INTO multipart_part (upload_id, part_number, etag, size, last_modified_ms, checksum)
                    VALUES ($upload_id, $part_number, $etag, $size, $last_modified_ms, $checksum)
                    ON CONFLICT (upload_id, part_number) DO UPDATE SET
                        etag = excluded.etag,
                        size = excluded.size,
                        last_modified_ms = excluded.last_modified_ms,
                        checksum = excluded.checksum
                    """;
                command.Parameters.AddWithValue("$upload_id", part.UploadId);
                command.Parameters.AddWithValue("$part_number", part.PartNumber);
                command.Parameters.AddWithValue("$etag", part.ETag);
                command.Parameters.AddWithValue("$size", part.Size);
                command.Parameters.AddWithValue("$last_modified_ms", part.LastModifiedMs);
                command.Parameters.AddWithValue("$checksum", (object?)part.Checksum ?? DBNull.Value);
                command.ExecuteNonQuery();
            },
            cancellationToken);
    }

    public Task<IReadOnlyList<MultipartPartRecord>> ListMultipartPartsAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);
        cancellationToken.ThrowIfCancellationRequested();

        using var connection = _database.OpenConnection();
        if (ReadUploadRow(connection, null, uploadId) is null)
        {
            throw new MetadataNotFoundException($"Upload '{uploadId}' does not exist.");
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT {PartColumns} FROM multipart_part WHERE upload_id = $upload_id " +
            "ORDER BY part_number";
        command.Parameters.AddWithValue("$upload_id", uploadId);

        using var reader = command.ExecuteReader();
        var parts = new List<MultipartPartRecord>();
        while (reader.Read())
        {
            parts.Add(ReadPart(reader));
        }

        return Task.FromResult<IReadOnlyList<MultipartPartRecord>>(parts);
    }

    public async Task AbortMultipartUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);

        await _writer.EnqueueAsync(
            context =>
            {
                using var command = context.Connection.CreateCommand();
                command.Transaction = context.Transaction;
                command.CommandText = "DELETE FROM multipart_upload WHERE upload_id = $upload_id";
                command.Parameters.AddWithValue("$upload_id", uploadId);
                if (command.ExecuteNonQuery() == 0)
                {
                    throw new MetadataNotFoundException($"Upload '{uploadId}' does not exist.");
                }
            },
            cancellationToken);
    }

    public async Task<ObjectRecord> CompleteMultipartUploadAsync(
        string uploadId,
        IReadOnlyList<int> partNumbers,
        string versionId,
        string? blobPath,
        long completedAtMs,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uploadId);
        ArgumentNullException.ThrowIfNull(partNumbers);
        ArgumentException.ThrowIfNullOrWhiteSpace(versionId);
        ValidatePartNumbers(partNumbers);

        ObjectRecord completed = null!;
        await _writer.EnqueueAsync(
            context =>
            {
                var upload = ReadUploadRow(context.Connection, context.Transaction, uploadId)
                    ?? throw new MetadataNotFoundException($"Upload '{uploadId}' does not exist.");

                var parts = LoadRequestedParts(
                    context.Connection,
                    context.Transaction,
                    uploadId,
                    partNumbers);

                completed = new ObjectRecord(
                    upload.Bucket,
                    upload.Key,
                    versionId,
                    IsLatest: true,
                    IsDeleteMarker: false,
                    Size: parts.Sum(part => part.Size),
                    ETag: MultipartETag.Compute(parts),
                    LastModifiedMs: completedAtMs,
                    ContentType: upload.ContentType,
                    StorageClass: upload.StorageClass,
                    MetadataJson: upload.MetadataJson,
                    OwnerId: upload.OwnerId,
                    BlobPath: blobPath);

                ClearLatest(context.Connection, context.Transaction, upload.Bucket, upload.Key);
                InsertObject(context.Connection, context.Transaction, completed);

                using var delete = context.Connection.CreateCommand();
                delete.Transaction = context.Transaction;
                delete.CommandText = "DELETE FROM multipart_upload WHERE upload_id = $upload_id";
                delete.Parameters.AddWithValue("$upload_id", uploadId);
                delete.ExecuteNonQuery();
            },
            cancellationToken);

        return completed;
    }

    private static void ValidatePartNumbers(IReadOnlyList<int> partNumbers)
    {
        if (partNumbers.Count == 0)
        {
            throw new ArgumentException("At least one part is required.", nameof(partNumbers));
        }

        for (var index = 0; index < partNumbers.Count; index++)
        {
            var partNumber = partNumbers[index];
            if (partNumber is < 1 or > 10000)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(partNumbers),
                    "Part numbers range from 1 to 10000.");
            }

            if (index > 0 && partNumber <= partNumbers[index - 1])
            {
                throw new ArgumentException(
                    "Part numbers must be strictly ascending.",
                    nameof(partNumbers));
            }
        }
    }

    private static List<MultipartPartRecord> LoadRequestedParts(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string uploadId,
        IReadOnlyList<int> partNumbers)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        var placeholders = new string[partNumbers.Count];
        for (var index = 0; index < partNumbers.Count; index++)
        {
            placeholders[index] = "$part_" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            command.Parameters.AddWithValue(placeholders[index], partNumbers[index]);
        }

        command.CommandText =
            $"SELECT {PartColumns} FROM multipart_part WHERE upload_id = $upload_id " +
            $"AND part_number IN ({string.Join(", ", placeholders)})";
        command.Parameters.AddWithValue("$upload_id", uploadId);

        var byNumber = new Dictionary<int, MultipartPartRecord>(partNumbers.Count);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var part = ReadPart(reader);
                byNumber.Add(part.PartNumber, part);
            }
        }

        var parts = new List<MultipartPartRecord>(partNumbers.Count);
        foreach (var partNumber in partNumbers)
        {
            if (!byNumber.TryGetValue(partNumber, out var part))
            {
                throw new MetadataConflictException($"Part {partNumber} has not been uploaded.");
            }

            parts.Add(part);
        }

        return parts;
    }

    private static MultipartUploadRecord? ReadUploadRow(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string uploadId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {UploadColumns} FROM multipart_upload WHERE upload_id = $upload_id";
        command.Parameters.AddWithValue("$upload_id", uploadId);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadUpload(reader) : null;
    }

    private static MultipartUploadRecord ReadUpload(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            S3KeyCodec.Decode(reader.GetFieldValue<byte[]>(2)),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8));

    private static MultipartPartRecord ReadPart(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.IsDBNull(5) ? null : reader.GetString(5));
}
