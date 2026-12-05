using System.Security.Cryptography;
using System.Text;

namespace S3Sharp.Protocol.S3.Signing;

/// <summary>
/// SigV4 key derivation and signature primitives. Public so streaming decoders
/// (aws-chunked) can continue the same signature chain.
/// </summary>
public static class SigV4SigningKey
{
    /// <summary>Derives the signing key for one date/region/service scope.</summary>
    public static byte[] Derive(
        string secretAccessKey,
        string date,
        string region,
        string service)
    {
        if (string.IsNullOrEmpty(secretAccessKey))
        {
            throw new ArgumentException("A secret access key is required.", nameof(secretAccessKey));
        }

        var key = HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretAccessKey), date);
        key = HmacSha256(key, region);
        key = HmacSha256(key, service);

        return HmacSha256(key, "aws4_request");
    }

    /// <summary>HMAC-SHA256 over the UTF-8 bytes of <paramref name="data"/>.</summary>
    public static byte[] HmacSha256(byte[] key, string data)
        => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    /// <summary>Returns the lowercase hexadecimal signature of <paramref name="stringToSign"/>.</summary>
    public static string ComputeSignature(byte[] signingKey, string stringToSign)
        => Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();

    /// <summary>Builds the SigV4 string-to-sign for a canonical request.</summary>
    public static string BuildStringToSign(
        string timestamp,
        SigV4CredentialScope scope,
        string canonicalRequest)
    {
        var hash = SigV4CanonicalRequest.ComputeSha256Hex(canonicalRequest);

        return $"{SigV4CredentialScope.Algorithm}\n{timestamp}\n{scope.Date}/{scope.Region}/{scope.Service}/aws4_request\n{hash}";
    }
}
