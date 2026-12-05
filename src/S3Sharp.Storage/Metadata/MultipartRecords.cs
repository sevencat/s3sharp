namespace S3Sharp.Storage.Metadata;

/// <summary>One row of the <c>multipart_upload</c> table.</summary>
public sealed record MultipartUploadRecord(
    string UploadId,
    string Bucket,
    string Key,
    long InitiatedAtMs,
    string OwnerId,
    string? ContentType,
    string StorageClass,
    string MetadataJson,
    string? ChecksumAlgorithm);

/// <summary>One row of the <c>multipart_part</c> table.</summary>
public sealed record MultipartPartRecord(
    string UploadId,
    int PartNumber,
    string ETag,
    long Size,
    long LastModifiedMs,
    string? Checksum);

/// <summary>The composite primary key of <see cref="MultipartPartRecord"/>.</summary>
public readonly record struct MultipartPartKey(string UploadId, int PartNumber);
