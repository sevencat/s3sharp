using S3Sharp.Protocol.S3.Signing;

namespace S3Sharp.Protocol.S3.Streaming;

/// <summary>
/// The SigV4 material an <see cref="AwsChunkedStream"/> needs to continue the signature chain
/// started by the request's <c>Authorization</c> header.
/// </summary>
public sealed record AwsChunkedSignature(
    string Timestamp,
    SigV4CredentialScope Scope,
    string SeedSignature,
    byte[] SigningKey)
{
    /// <summary>The <c>{date}/{region}/{service}/aws4_request</c> line shared by every string-to-sign.</summary>
    public string ScopeValue => $"{Scope.Date}/{Scope.Region}/{Scope.Service}/aws4_request";

    /// <summary>Derives the signing key from a secret access key and the request's scope.</summary>
    public static AwsChunkedSignature Create(
        string timestamp,
        SigV4CredentialScope scope,
        string seedSignature,
        string secretAccessKey)
        => new(
            timestamp,
            scope,
            seedSignature,
            SigV4SigningKey.Derive(secretAccessKey, scope.Date, scope.Region, scope.Service));
}
