namespace S3Sharp.Protocol.S3.Signing;

/// <summary>
/// The parsed contents of an <c>Authorization: AWS4-HMAC-SHA256 ...</c> header.
/// </summary>
public sealed class SigV4AuthorizationHeader
{
    private SigV4AuthorizationHeader(
        SigV4CredentialScope scope,
        IReadOnlyList<string> signedHeaders,
        string signature)
    {
        Scope = scope;
        SignedHeaders = signedHeaders;
        Signature = signature;
    }

    public SigV4CredentialScope Scope { get; }

    /// <summary>Lowercase header names, in the order printed in the header.</summary>
    public IReadOnlyList<string> SignedHeaders { get; }

    /// <summary>Lowercase hexadecimal HMAC-SHA256 signature.</summary>
    public string Signature { get; }

    public static bool TryParse(string? value, out SigV4AuthorizationHeader? header)
    {
        header = null;

        if (string.IsNullOrEmpty(value)
            || !value.StartsWith(SigV4CredentialScope.Algorithm, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = value[SigV4CredentialScope.Algorithm.Length..].TrimStart();
        if (rest.Length == 0)
        {
            return false;
        }

        string? credential = null;
        string? signedHeaders = null;
        string? signature = null;

        foreach (var part in rest.Split(','))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
            {
                return false;
            }

            var name = part[..separator].Trim();
            var attribute = part[(separator + 1)..].Trim();

            if (name.Equals("Credential", StringComparison.OrdinalIgnoreCase))
            {
                credential = attribute;
            }
            else if (name.Equals("SignedHeaders", StringComparison.OrdinalIgnoreCase))
            {
                signedHeaders = attribute;
            }
            else if (name.Equals("Signature", StringComparison.OrdinalIgnoreCase))
            {
                signature = attribute;
            }
            else
            {
                return false;
            }
        }

        if (!SigV4CredentialScope.TryParseCredential(credential, out var scope)
            || !TryParseHeaderNames(signedHeaders, out var names)
            || !IsHexSignature(signature))
        {
            return false;
        }

        header = new SigV4AuthorizationHeader(scope, names, signature!.ToLowerInvariant());
        return true;
    }

    internal static bool TryParseHeaderNames(string? value, out IReadOnlyList<string> names)
    {
        names = Array.Empty<string>();

        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var parts = value.Split(';');
        var result = new string[parts.Length];

        for (var i = 0; i < parts.Length; i++)
        {
            var name = parts[i].Trim().ToLowerInvariant();
            if (name.Length == 0)
            {
                return false;
            }

            result[i] = name;
        }

        names = result;
        return true;
    }

    internal static bool IsHexSignature(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }
}
