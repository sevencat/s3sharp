namespace S3Sharp.Protocol.S3.Serialization;

/// <summary>An S3 owner, as embedded in bucket and version listings.</summary>
public sealed record S3Owner(string Id, string? DisplayName = null);

/// <summary>A bucket entry in a <c>ListBuckets</c> response.</summary>
public sealed record S3BucketInfo(string Name, DateTimeOffset CreationDate);

/// <summary>An object entry in a <c>ListObjectsV2</c> response.</summary>
public sealed record S3ObjectInfo(
    string Key,
    DateTimeOffset LastModified,
    string ETag,
    long Size,
    string StorageClass = "STANDARD");

/// <summary>
/// An object entry in a <c>ListObjectVersions</c> response. Delete markers share
/// the shape but carry no size or storage class.
/// </summary>
public sealed record S3ObjectVersionInfo(
    string Key,
    string VersionId,
    bool IsLatest,
    DateTimeOffset LastModified,
    string ETag,
    long Size,
    string StorageClass = "STANDARD",
    S3Owner? Owner = null,
    bool IsDeleteMarker = false);

/// <summary>The payload of a <c>ListBuckets</c> response.</summary>
public sealed record S3ListBucketsResult(
    IReadOnlyList<S3BucketInfo> Buckets,
    S3Owner? Owner = null,
    string? Prefix = null,
    string? ContinuationToken = null);

/// <summary>The payload of a <c>ListObjectsV2</c> response.</summary>
public sealed record S3ListObjectsV2Result(
    string Bucket,
    IReadOnlyList<S3ObjectInfo> Objects,
    IReadOnlyList<string> CommonPrefixes,
    string? Prefix = null,
    string? Delimiter = null,
    int MaxKeys = 1000,
    int? KeyCount = null,
    bool IsTruncated = false,
    string? ContinuationToken = null,
    string? NextContinuationToken = null,
    string? StartAfter = null);

/// <summary>
/// The payload of a <c>ListObjects</c> (v1) response. V1 has no key count and
/// reports continuation through <see cref="NextMarker"/> instead of a token.
/// </summary>
public sealed record S3ListObjectsV1Result(
    string Bucket,
    IReadOnlyList<S3ObjectInfo> Objects,
    IReadOnlyList<string> CommonPrefixes,
    string? Prefix = null,
    string? Delimiter = null,
    string? Marker = null,
    string? NextMarker = null,
    int MaxKeys = 1000,
    bool IsTruncated = false);

/// <summary>The payload of a <c>ListObjectVersions</c> response.</summary>
public sealed record S3ListVersionsResult(
    string Bucket,
    IReadOnlyList<S3ObjectVersionInfo> Versions,
    IReadOnlyList<string> CommonPrefixes,
    string? Prefix = null,
    string? Delimiter = null,
    string? KeyMarker = null,
    string? VersionIdMarker = null,
    string? NextKeyMarker = null,
    string? NextVersionIdMarker = null,
    int MaxKeys = 1000,
    bool IsTruncated = false);

/// <summary>One identifier from a <c>DeleteObjects</c> request.</summary>
public sealed record S3ObjectIdentifier(string Key, string? VersionId = null);

/// <summary>The parsed body of a <c>POST ?delete</c> request.</summary>
public sealed record S3DeleteRequest(
    IReadOnlyList<S3ObjectIdentifier> Objects,
    bool Quiet = false);

/// <summary>An object the server deleted.</summary>
public sealed record S3DeletedObject(string Key, string? VersionId = null);

/// <summary>An object the server failed to delete.</summary>
public sealed record S3DeleteFailure(
    string Key,
    string Code,
    string Message,
    string? VersionId = null);

/// <summary>The payload of a <c>DeleteObjects</c> response.</summary>
public sealed record S3DeleteResult(
    IReadOnlyList<S3DeletedObject> Deleted,
    IReadOnlyList<S3DeleteFailure> Errors);

/// <summary>The payload of a <c>CopyObject</c> response.</summary>
public sealed record S3CopyObjectResult(DateTimeOffset LastModified, string ETag);

/// <summary>One uploaded part in a <c>ListParts</c> response.</summary>
public sealed record S3MultipartPart(
    int PartNumber,
    DateTimeOffset LastModified,
    string ETag,
    long Size,
    string? Checksum = null);

/// <summary>The payload of a <c>ListParts</c> response.</summary>
public sealed record S3ListPartsResult(
    string Bucket,
    string Key,
    string UploadId,
    IReadOnlyList<S3MultipartPart> Parts,
    int PartNumberMarker = 0,
    int NextPartNumberMarker = 0,
    int MaxParts = 1000,
    bool IsTruncated = false,
    string StorageClass = "STANDARD",
    S3Owner? Owner = null,
    string? ChecksumAlgorithm = null);

/// <summary>One unfinished upload in a <c>ListMultipartUploads</c> response.</summary>
public sealed record S3MultipartUploadSummary(
    string Key,
    string UploadId,
    DateTimeOffset Initiated,
    string StorageClass = "STANDARD",
    S3Owner? Owner = null);

/// <summary>The payload of a <c>ListMultipartUploads</c> response.</summary>
public sealed record S3ListMultipartUploadsResult(
    string Bucket,
    IReadOnlyList<S3MultipartUploadSummary> Uploads,
    IReadOnlyList<string> CommonPrefixes,
    string? Prefix = null,
    string? Delimiter = null,
    string? KeyMarker = null,
    string? UploadIdMarker = null,
    string? NextKeyMarker = null,
    string? NextUploadIdMarker = null,
    int MaxUploads = 1000,
    bool IsTruncated = false);

/// <summary>One part entry of a <c>CompleteMultipartUpload</c> request.</summary>
public sealed record S3CompletedPart(int PartNumber, string ETag);

/// <summary>The parsed body of a <c>POST ?uploadId=...</c> request.</summary>
public sealed record S3CompleteMultipartUploadRequest(IReadOnlyList<S3CompletedPart> Parts);

/// <summary>The payload of a <c>CompleteMultipartUpload</c> response.</summary>
public sealed record S3CompleteMultipartUploadResult(
    string Location,
    string Bucket,
    string Key,
    string ETag);

/// <summary>The payload of a <c>CreateMultipartUpload</c> response.</summary>
public sealed record S3CreateMultipartUploadResult(
    string Bucket,
    string Key,
    string UploadId);
