using System.Globalization;

namespace S3Sharp.Protocol.S3.Signing;

/// <summary>
/// The parsed signature parameters of a presigned URL. The signature covers every
/// query parameter except <c>X-Amz-Signature</c>, so callers keep the original
/// query list untouched on <see cref="SigV4Request"/>.
/// </summary>
public sealed class SigV4PresignedRequest
{
    /// <summary>The payload hash presigned S3 URLs use unless told otherwise.</summary>
    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";

    /// <summary>The longest lifetime S3 accepts for a presigned URL, in seconds.</summary>
    public const int MaxExpiresInSeconds = 604800;

    private SigV4PresignedRequest(
        SigV4CredentialScope scope,
        IReadOnlyList<string> signedHeaders,
        string signature,
        DateTimeOffset timestamp,
        int expiresInSeconds,
        string payloadHash)
    {
        Scope = scope;
        SignedHeaders = signedHeaders;
        Signature = signature;
        Timestamp = timestamp;
        ExpiresInSeconds = expiresInSeconds;
        PayloadHash = payloadHash;
    }

    public SigV4CredentialScope Scope { get; }

    /// <summary>Lowercase header names the client signed.</summary>
    public IReadOnlyList<string> SignedHeaders { get; }

    /// <summary>Lowercase hexadecimal HMAC-SHA256 signature.</summary>
    public string Signature { get; }

    /// <summary>The value of <c>X-Amz-Date</c>.</summary>
    public DateTimeOffset Timestamp { get; }

    /// <summary>The lifetime the client requested, in seconds.</summary>
    public int ExpiresInSeconds { get; }

    /// <summary>
    /// The value of <c>X-Amz-Content-Sha256</c>, or <c>UNSIGNED-PAYLOAD</c>
    /// when the query parameter is absent.
    /// </summary>
    public string PayloadHash { get; }

    public static bool TryParse(
        IEnumerable<KeyValuePair<string, string>> query,
        out SigV4PresignedRequest? presigned)
    {
        presigned = null;

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query)
        {
            parameters[pair.Key] = pair.Value;
        }

        if (!parameters.TryGetValue("X-Amz-Algorithm", out var algorithm)
            || !algorithm.Equals(SigV4CredentialScope.Algorithm, StringComparison.Ordinal)
            || !parameters.TryGetValue("X-Amz-Credential", out var credential)
            || !SigV4CredentialScope.TryParseCredential(credential, out var scope)
            || !parameters.TryGetValue("X-Amz-Date", out var date)
            || !SigV4Timestamp.TryParse(date, out var timestamp)
            || !parameters.TryGetValue("X-Amz-Expires", out var expiresValue)
            || !int.TryParse(expiresValue, NumberStyles.None, CultureInfo.InvariantCulture, out var expires)
            || expires <= 0
            || expires > MaxExpiresInSeconds
            || !parameters.TryGetValue("X-Amz-SignedHeaders", out var signedHeadersValue)
            || !SigV4AuthorizationHeader.TryParseHeaderNames(signedHeadersValue, out var signedHeaders)
            || !parameters.TryGetValue("X-Amz-Signature", out var signature)
            || !SigV4AuthorizationHeader.IsHexSignature(signature))
        {
            return false;
        }

        var payloadHash = parameters.TryGetValue("X-Amz-Content-Sha256", out var contentHash)
            && !string.IsNullOrEmpty(contentHash)
            ? contentHash
            : UnsignedPayload;

        presigned = new SigV4PresignedRequest(
            scope,
            signedHeaders,
            signature!.ToLowerInvariant(),
            timestamp,
            expires,
            payloadHash);

        return true;
    }
}
