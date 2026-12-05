namespace S3Sharp.Protocol.S3.Routing;

/// <summary>
/// One S3 operation, classified once from the HTTP method, resolved address,
/// query subresources, and copy header. Sealed leaf records let the dispatcher
/// use exhaustive pattern matching and log a stable operation name.
/// </summary>
public abstract record S3Operation;

public sealed record ListBucketsOperation : S3Operation;

public sealed record UnsupportedServiceOperation : S3Operation;

public sealed record CreateBucketOperation(string BucketName) : S3Operation;

public sealed record HeadBucketOperation(string BucketName) : S3Operation;

public sealed record DeleteBucketOperation(string BucketName) : S3Operation;

public sealed record ListObjectsOperation(string BucketName, bool IsV2) : S3Operation;

public sealed record ListObjectVersionsOperation(string BucketName) : S3Operation;

public sealed record GetBucketLocationOperation(string BucketName) : S3Operation;

public sealed record GetBucketPolicyOperation(string BucketName) : S3Operation;

public sealed record PutBucketPolicyOperation(string BucketName) : S3Operation;

public sealed record DeleteBucketPolicyOperation(string BucketName) : S3Operation;

public sealed record DeleteObjectsOperation(string BucketName) : S3Operation;

/// <summary>
/// Browser CORS preflight for a bucket or object. It carries only the bucket
/// because that is all a preflight is allowed to reveal before authentication.
/// </summary>
public sealed record S3CorsPreflightOperation(string BucketName) : S3Operation;

/// <summary>
/// A bucket request whose subresource is known but not implemented yet.
/// <paramref name="Subresource"/> is <see langword="null"/> when no subresource
/// matched and only the HTTP method was unsupported.
/// </summary>
public sealed record UnsupportedBucketOperation(string BucketName, string? Subresource) : S3Operation;

public sealed record GetObjectOperation(string BucketName, string ObjectKey) : S3Operation;

public sealed record HeadObjectOperation(string BucketName, string ObjectKey) : S3Operation;

public sealed record PutObjectOperation(string BucketName, string ObjectKey) : S3Operation;

public sealed record CopyObjectOperation(string BucketName, string ObjectKey) : S3Operation;

public sealed record DeleteObjectOperation(string BucketName, string ObjectKey) : S3Operation;

/// <summary><c>POST /bucket/key?uploads</c> starts a multipart upload.</summary>
public sealed record CreateMultipartUploadOperation(string BucketName, string ObjectKey) : S3Operation;

/// <summary><c>PUT /bucket/key?partNumber=N&amp;uploadId=...</c> uploads one part.</summary>
public sealed record UploadPartOperation(
    string BucketName,
    string ObjectKey,
    string UploadId,
    int PartNumber) : S3Operation;

/// <summary><c>POST /bucket/key?uploadId=...</c> merges the uploaded parts into an object.</summary>
public sealed record CompleteMultipartUploadOperation(
    string BucketName,
    string ObjectKey,
    string UploadId) : S3Operation;

/// <summary><c>DELETE /bucket/key?uploadId=...</c> discards an upload and its parts.</summary>
public sealed record AbortMultipartUploadOperation(
    string BucketName,
    string ObjectKey,
    string UploadId) : S3Operation;

/// <summary><c>GET /bucket/key?uploadId=...</c> lists the parts uploaded so far.</summary>
public sealed record ListPartsOperation(
    string BucketName,
    string ObjectKey,
    string UploadId) : S3Operation;

/// <summary><c>GET /bucket?uploads</c> lists the unfinished uploads of a bucket.</summary>
public sealed record ListMultipartUploadsOperation(string BucketName) : S3Operation;

/// <summary>
/// An object request whose subresource is known but not implemented yet.
/// <paramref name="Subresource"/> is <see langword="null"/> when no subresource
/// matched and only the HTTP method was unsupported.
/// </summary>
public sealed record UnsupportedObjectOperation(string BucketName, string ObjectKey, string? Subresource) : S3Operation;
