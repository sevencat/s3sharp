using S3Sharp.Protocol.S3.Serialization;

namespace S3Sharp.Protocol.S3.Streaming;

/// <summary>
/// Raised while decoding an <c>aws-chunked</c> body. <see cref="ErrorCode"/> is an S3 error code
/// (see <see cref="S3ErrorCodes"/>) so the HTTP layer can render the matching error document.
/// </summary>
public sealed class AwsChunkedException : Exception
{
    public AwsChunkedException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    /// <summary>The S3 error code, for example <c>BadDigest</c> or <c>SignatureDoesNotMatch</c>.</summary>
    public string ErrorCode { get; }

    /// <summary>The HTTP status that pairs with <see cref="ErrorCode"/>.</summary>
    public int StatusCode => S3ErrorCodes.GetStatusCode(ErrorCode);
}
