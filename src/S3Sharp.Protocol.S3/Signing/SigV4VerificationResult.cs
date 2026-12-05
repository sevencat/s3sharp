namespace S3Sharp.Protocol.S3.Signing;

/// <summary>Why a request failed SigV4 verification.</summary>
public enum SigV4Failure
{
    None = 0,

    /// <summary>The request carries no signature at all.</summary>
    MissingAuthorization,

    /// <summary>The signature block cannot be parsed.</summary>
    MalformedAuthorization,

    /// <summary>The signature never covers the <c>host</c> header or a mandatory header is unsigned.</summary>
    MissingSignedHeader,

    /// <summary>The request declares no payload hash to sign.</summary>
    MissingPayloadHash,

    /// <summary>The <c>x-amz-content-sha256</c> header does not match the computed body hash.</summary>
    PayloadHashMismatch,

    /// <summary>The request has no timestamp from which to check freshness.</summary>
    TimestampMissing,

    /// <summary>The timestamp is not in ISO 8601 basic format.</summary>
    TimestampMalformed,

    /// <summary>The request timestamp is too far from the server clock.</summary>
    ClockSkew,

    /// <summary>A presigned URL's lifetime is zero, negative, or too long.</summary>
    InvalidExpiry,

    /// <summary>The presigned URL has expired.</summary>
    PresignExpired,

    /// <summary>The credential scope targets a different service or region.</summary>
    ScopeMismatch,

    /// <summary>The computed signature does not match the one supplied.</summary>
    SignatureMismatch,
}

/// <summary>The outcome of SigV4 verification.</summary>
public readonly record struct SigV4VerificationResult(
    bool IsValid,
    SigV4Failure Failure,
    string Message)
{
    public static SigV4VerificationResult Success { get; } =
        new(true, SigV4Failure.None, "OK");

    public static SigV4VerificationResult Fail(SigV4Failure failure, string message)
        => new(false, failure, message);
}
