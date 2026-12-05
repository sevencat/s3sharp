namespace S3Sharp.Protocol.S3.Serialization;

/// <summary>An S3 error document, rendered by <see cref="S3Xml.Error"/>.</summary>
public sealed record S3Error(
    string Code,
    string Message,
    string? Resource = null,
    string? RequestId = null)
{
    /// <summary>The HTTP status that pairs with this error code.</summary>
    public int StatusCode => S3ErrorCodes.GetStatusCode(Code);
}

/// <summary>The S3 error codes this server emits and their HTTP statuses.</summary>
public static class S3ErrorCodes
{
    public const string AccessDenied = "AccessDenied";
    public const string AuthorizationHeaderMalformed = "AuthorizationHeaderMalformed";
    public const string AuthorizationQueryParametersError = "AuthorizationQueryParametersError";
    public const string BadDigest = "BadDigest";
    public const string BucketAlreadyExists = "BucketAlreadyExists";
    public const string BucketAlreadyOwnedByYou = "BucketAlreadyOwnedByYou";
    public const string BucketNotEmpty = "BucketNotEmpty";
    public const string EntityTooLarge = "EntityTooLarge";
    public const string EntityTooSmall = "EntityTooSmall";
    public const string ExpiredToken = "ExpiredToken";
    public const string IncompleteBody = "IncompleteBody";
    public const string InternalError = "InternalError";
    public const string InvalidAccessKeyId = "InvalidAccessKeyId";
    public const string InvalidArgument = "InvalidArgument";
    public const string InvalidBucketName = "InvalidBucketName";
    public const string InvalidDigest = "InvalidDigest";
    public const string InvalidPart = "InvalidPart";
    public const string InvalidPartOrder = "InvalidPartOrder";
    public const string InvalidRange = "InvalidRange";
    public const string InvalidRequest = "InvalidRequest";
    public const string InvalidToken = "InvalidToken";
    public const string KeyTooLongError = "KeyTooLongError";
    public const string MalformedPolicy = "MalformedPolicy";
    public const string MalformedXML = "MalformedXML";
    public const string MethodNotAllowed = "MethodNotAllowed";
    public const string MissingContentLength = "MissingContentLength";
    public const string NoSuchBucket = "NoSuchBucket";
    public const string NoSuchBucketPolicy = "NoSuchBucketPolicy";
    public const string NoSuchKey = "NoSuchKey";
    public const string NoSuchUpload = "NoSuchUpload";
    public const string NoSuchVersion = "NoSuchVersion";
    public const string NotImplemented = "NotImplemented";
    public const string NotModified = "NotModified";
    public const string PreconditionFailed = "PreconditionFailed";
    public const string RequestTimeTooSkewed = "RequestTimeTooSkewed";
    public const string ServiceUnavailable = "ServiceUnavailable";
    public const string SignatureDoesNotMatch = "SignatureDoesNotMatch";
    public const string SlowDown = "SlowDown";
    public const string TooManyBuckets = "TooManyBuckets";
    public const string UnexpectedContent = "UnexpectedContent";

    /// <summary>Maps an S3 error code to its HTTP status; unknown codes are client errors.</summary>
    public static int GetStatusCode(string code)
        => code switch
        {
            NotModified => 304,
            AccessDenied
                or AuthorizationHeaderMalformed
                or ExpiredToken
                or InvalidAccessKeyId
                or InvalidToken
                or RequestTimeTooSkewed
                or SignatureDoesNotMatch => 403,
            NoSuchBucket or NoSuchBucketPolicy or NoSuchKey or NoSuchUpload or NoSuchVersion => 404,
            MethodNotAllowed => 405,
            BucketAlreadyExists or BucketAlreadyOwnedByYou or BucketNotEmpty => 409,
            MissingContentLength => 411,
            PreconditionFailed => 412,
            InvalidRange => 416,
            InternalError => 500,
            NotImplemented => 501,
            ServiceUnavailable or SlowDown => 503,
            _ => 400,
        };
}
