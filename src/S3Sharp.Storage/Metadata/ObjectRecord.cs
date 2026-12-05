namespace S3Sharp.Storage.Metadata;

/// <summary>One row of the <c>object</c> table.</summary>
/// <param name="Key">The object key as text; it is stored as UTF-8 bytes via <see cref="S3KeyCodec"/>.</param>
/// <param name="ETag">The entity tag including surrounding quotes.</param>
/// <param name="MetadataJson">User metadata serialised as a JSON object.</param>
/// <param name="BlobPath">Relative path of the payload blob; <see langword="null"/> for delete markers.</param>
public sealed record ObjectRecord(
    string Bucket,
    string Key,
    string VersionId,
    bool IsLatest,
    bool IsDeleteMarker,
    long Size,
    string ETag,
    long LastModifiedMs,
    string? ContentType,
    string StorageClass,
    string MetadataJson,
    string OwnerId,
    string? BlobPath);

/// <summary>The composite primary key of <see cref="ObjectRecord"/>.</summary>
public readonly record struct ObjectVersionKey(string Bucket, string Key, string VersionId);
