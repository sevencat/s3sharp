using System.Security.Cryptography;
using System.Text;

namespace S3Sharp.Protocol.S3.Signing;

/// <summary>
/// Builds the SigV4 canonical request and its SHA-256 hash.
/// </summary>
public static class SigV4CanonicalRequest
{
    private const string SignatureParameter = "X-Amz-Signature";

    /// <summary>
    /// Builds the canonical request for <paramref name="request"/>.
    /// Set <paramref name="isPresigned"/> for URLs, where <c>X-Amz-Signature</c>
    /// itself is excluded from the canonical query string.
    /// </summary>
    public static string Build(
        SigV4Request request,
        IReadOnlyList<string> signedHeaders,
        string payloadHash,
        bool isPresigned = false)
    {
        var builder = new StringBuilder(256);

        builder.Append(request.Method).Append('\n');
        builder.Append(EncodePath(request.Path)).Append('\n');
        builder.Append(BuildQuery(request.Query, isPresigned)).Append('\n');

        foreach (var name in signedHeaders)
        {
            var values = request.GetHeaderValues(name);
            if (values.Count == 0)
            {
                throw new InvalidOperationException($"Signed header '{name}' is missing from the request.");
            }

            builder.Append(name).Append(':');
            for (var i = 0; i < values.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                AppendHeaderValue(builder, values[i]);
            }

            builder.Append('\n');
        }

        builder.Append('\n');
        builder.Append(string.Join(";", signedHeaders)).Append('\n');
        builder.Append(payloadHash);

        return builder.ToString();
    }

    /// <summary>Returns the lowercase hexadecimal SHA-256 of the UTF-8 bytes of <paramref name="value"/>.</summary>
    public static string ComputeSha256Hex(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>Returns the lowercase hexadecimal SHA-256 of <paramref name="value"/>.</summary>
    public static string ComputeSha256Hex(ReadOnlySpan<byte> value)
        => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();

    /// <summary>
    /// Encodes and sorts query parameters for use in a URL, including every
    /// parameter listed. Callers building presigned URLs pass the signed query
    /// plus <c>X-Amz-Signature</c>.
    /// </summary>
    internal static string BuildQueryString(IReadOnlyList<KeyValuePair<string, string>> query)
        => BuildQuery(query, isPresigned: false);

    internal static string EncodePath(string path)
    {
        var builder = new StringBuilder(path.Length + 8);

        foreach (var value in Encoding.UTF8.GetBytes(path))
        {
            if (value == (byte)'/')
            {
                builder.Append('/');
            }
            else
            {
                AppendEncoded(builder, value);
            }
        }

        return builder.ToString();
    }

    private static string BuildQuery(
        IReadOnlyList<KeyValuePair<string, string>> query,
        bool isPresigned)
    {
        if (query.Count == 0)
        {
            return string.Empty;
        }

        var pairs = new List<(string Name, string Value)>(query.Count);
        foreach (var pair in query)
        {
            if (isPresigned
                && pair.Key.Equals(SignatureParameter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            pairs.Add((Encode(pair.Key), Encode(pair.Value ?? string.Empty)));
        }

        pairs.Sort(static (left, right) =>
        {
            var byName = string.CompareOrdinal(left.Name, right.Name);
            return byName != 0 ? byName : string.CompareOrdinal(left.Value, right.Value);
        });

        var builder = new StringBuilder();
        for (var i = 0; i < pairs.Count; i++)
        {
            if (i > 0)
            {
                builder.Append('&');
            }

            builder.Append(pairs[i].Name).Append('=').Append(pairs[i].Value);
        }

        return builder.ToString();
    }

    private static string Encode(string value)
    {
        var builder = new StringBuilder(value.Length + 8);

        foreach (var current in Encoding.UTF8.GetBytes(value))
        {
            AppendEncoded(builder, current);
        }

        return builder.ToString();
    }

    private static void AppendEncoded(StringBuilder builder, byte value)
    {
        if (IsUnreserved(value))
        {
            builder.Append((char)value);
            return;
        }

        builder.Append('%');
        builder.Append(HexDigits[value >> 4]);
        builder.Append(HexDigits[value & 0x0F]);
    }

    private static bool IsUnreserved(byte value)
        => value is >= (byte)'A' and <= (byte)'Z'
            or >= (byte)'a' and <= (byte)'z'
            or >= (byte)'0' and <= (byte)'9'
            or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~';

    private static void AppendHeaderValue(StringBuilder builder, string value)
    {
        var pendingSpace = false;
        var wrote = false;

        foreach (var ch in value.Trim())
        {
            if (ch is ' ' or '\t')
            {
                if (wrote)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
            wrote = true;
        }
    }

    private const string HexDigits = "0123456789ABCDEF";
}
