using S3Sharp.Protocol.S3.Serialization;
using S3Sharp.Protocol.S3.Streaming;

namespace S3Sharp.Protocol.S3.Auth;

/// <summary>
/// The outcome of authenticating an S3 request: either the resolved identity or
/// the S3 error the data plane should render. Errors use the S3 error codes so
/// the HTTP layer only has to copy <see cref="S3Error.StatusCode"/>.
/// </summary>
/// <param name="Identity">The verified caller, or <see langword="null"/> on failure.</param>
/// <param name="Error">The error to render, or <see langword="null"/> on success.</param>
/// <param name="ChunkedSignature">
/// The seed signature and signing key that continue an <c>aws-chunked</c> body.
/// Present only for a header-signed request that carried <c>x-amz-date</c>, so
/// the upload handler can verify each chunk without re-deriving the key.
/// </param>
public readonly record struct S3AuthenticationResult(
    S3Identity? Identity,
    S3Error? Error,
    AwsChunkedSignature? ChunkedSignature = null)
{
    public bool Succeeded => Identity is not null;

    public static S3AuthenticationResult Success(
        S3Identity identity,
        AwsChunkedSignature? chunkedSignature = null)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new(identity, null, chunkedSignature);
    }

    public static S3AuthenticationResult Fail(string code, string message)
        => new(null, new S3Error(code, message));
}
