namespace S3Sharp.Protocol.S3.Routing;

/// <summary>
/// A syntactically resolved S3 request target. Resolution happens before signature
/// verification and says nothing about whether the bucket or object exists.
/// The hierarchy is exhaustive: every request is either service-, bucket-, or
/// object-scoped, so dispatchers can pattern match without a nullable-bucket state.
/// </summary>
public abstract record S3Address;

/// <summary>The service root, for example <c>GET /</c>.</summary>
public sealed record S3ServiceAddress : S3Address;

/// <summary>A bucket-level request, for example <c>GET /photos?list-type=2</c>.</summary>
public sealed record S3BucketAddress(string BucketName, bool IsVirtualHostedStyle) : S3Address;

/// <summary>An object-level request, for example <c>GET /photos/cat.jpg</c>.</summary>
public sealed record S3ObjectAddress(string BucketName, string ObjectKey, bool IsVirtualHostedStyle) : S3Address;
