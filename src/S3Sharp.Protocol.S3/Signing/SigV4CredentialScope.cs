namespace S3Sharp.Protocol.S3.Signing;

/// <summary>
/// The credential scope of a SigV4 request:
/// <c>{access-key}/{date}/{region}/{service}/aws4_request</c>.
/// Parsing only; the signature itself is verified by <see cref="SigV4Verifier"/>.
/// </summary>
public readonly record struct SigV4CredentialScope(
    string AccessKeyId,
    string Date,
    string Region,
    string Service)
{
    /// <summary>The only signing algorithm this library implements.</summary>
    public const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>Parses the scope out of a full <c>Authorization</c> header value.</summary>
    public static bool TryParse(string? authorizationHeader, out SigV4CredentialScope scope)
    {
        scope = default;

        if (string.IsNullOrEmpty(authorizationHeader)
            || !authorizationHeader.StartsWith(Algorithm, StringComparison.Ordinal))
        {
            return false;
        }

        var start = authorizationHeader.IndexOf("Credential=", StringComparison.Ordinal);
        if (start < 0)
        {
            return false;
        }

        start += "Credential=".Length;
        var end = authorizationHeader.IndexOf(',', start);
        var credential = (end < 0 ? authorizationHeader[start..] : authorizationHeader[start..end]).Trim();

        return TryParseCredential(credential, out scope);
    }

    /// <summary>
    /// Parses a bare <c>Credential</c> value. Presigned requests carry the same
    /// value in the <c>X-Amz-Credential</c> query parameter.
    /// </summary>
    public static bool TryParseCredential(string? credential, out SigV4CredentialScope scope)
    {
        scope = default;

        if (string.IsNullOrEmpty(credential))
        {
            return false;
        }

        var parts = credential.Split('/');
        if (parts.Length != 5 || !parts[4].Equals("aws4_request", StringComparison.Ordinal))
        {
            return false;
        }

        if (parts[0].Length == 0
            || parts[1].Length != 8
            || parts[2].Length == 0
            || parts[3].Length == 0)
        {
            return false;
        }

        foreach (var ch in parts[1])
        {
            if (ch is < '0' or > '9')
            {
                return false;
            }
        }

        scope = new SigV4CredentialScope(parts[0], parts[1], parts[2], parts[3]);
        return true;
    }
}
