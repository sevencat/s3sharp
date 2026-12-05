using System.Diagnostics.CodeAnalysis;

namespace S3Sharp.Protocol.S3.Streaming;

/// <summary>
/// The three <c>aws-chunked</c> payload shapes a client can announce through
/// <c>x-amz-content-sha256</c>.
/// </summary>
public sealed record AwsChunkedPayloadType
{
    /// <summary>Signed chunks, no trailing headers.</summary>
    public const string SignedValue = "STREAMING-AWS4-HMAC-SHA256-PAYLOAD";

    /// <summary>Signed chunks plus a signed trailing-header block.</summary>
    public const string SignedTrailerValue = "STREAMING-AWS4-HMAC-SHA256-PAYLOAD-TRAILER";

    /// <summary>Unsigned chunks plus a trailing-header block.</summary>
    public const string UnsignedTrailerValue = "STREAMING-UNSIGNED-PAYLOAD-TRAILER";

    private AwsChunkedPayloadType(string value, bool isSigned, bool hasTrailers)
    {
        Value = value;
        IsSigned = isSigned;
        HasTrailers = hasTrailers;
    }

    /// <summary>Signed chunks, no trailing headers.</summary>
    public static AwsChunkedPayloadType Signed { get; } = new(SignedValue, isSigned: true, hasTrailers: false);

    /// <summary>Signed chunks plus a signed trailing-header block.</summary>
    public static AwsChunkedPayloadType SignedTrailer { get; } = new(SignedTrailerValue, isSigned: true, hasTrailers: true);

    /// <summary>Unsigned chunks plus a trailing-header block.</summary>
    public static AwsChunkedPayloadType UnsignedTrailer { get; } = new(UnsignedTrailerValue, isSigned: false, hasTrailers: true);

    /// <summary>The literal the client sent in <c>x-amz-content-sha256</c>.</summary>
    public string Value { get; }

    /// <summary>Whether each chunk carries a <c>chunk-signature</c> continuation.</summary>
    public bool IsSigned { get; }

    /// <summary>Whether a trailing-header block follows the terminating zero chunk.</summary>
    public bool HasTrailers { get; }

    /// <summary>
    /// Parses an <c>x-amz-content-sha256</c> value. Returns false for ordinary payload hashes and
    /// for <c>UNSIGNED-PAYLOAD</c>, neither of which is framed as <c>aws-chunked</c>.
    /// </summary>
    public static bool TryParse(
        string? payloadHash,
        [NotNullWhen(true)] out AwsChunkedPayloadType? payloadType)
    {
        switch (payloadHash)
        {
            case SignedValue:
                payloadType = Signed;
                return true;
            case SignedTrailerValue:
                payloadType = SignedTrailer;
                return true;
            case UnsignedTrailerValue:
                payloadType = UnsignedTrailer;
                return true;
            default:
                payloadType = null;
                return false;
        }
    }
}
