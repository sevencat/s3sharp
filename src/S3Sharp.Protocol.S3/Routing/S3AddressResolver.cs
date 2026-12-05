using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace S3Sharp.Protocol.S3.Routing;

/// <summary>
/// Extracts bucket and key from a request target. This is deliberately syntactic:
/// it does not check bucket-name rules, existence, policy, or permissions.
/// </summary>
public static class S3AddressResolver
{
    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    /// <summary>
    /// Resolves a host and an origin-form path into an <see cref="S3Address"/>.
    /// </summary>
    /// <param name="host">Host header value, with or without a port.</param>
    /// <param name="path">
    /// Request-target path, percent-encoded exactly as it was received. It is decoded
    /// once here; callers must not pre-decode it.
    /// </param>
    /// <param name="options">Host and alias rules.</param>
    /// <param name="address">The resolved address when this returns <see langword="true"/>.</param>
    /// <returns>
    /// <see langword="false"/> for a path that is not origin-form or that contains a
    /// malformed percent escape or invalid UTF-8.
    /// </returns>
    public static bool TryResolve(
        string host,
        string path,
        S3AddressingOptions options,
        [NotNullWhen(true)] out S3Address? address)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(options);

        address = null;

        if (path.Length == 0 || path[0] != '/')
        {
            return false;
        }

        var normalizedHost = NormalizeHost(host);
        var trimmedPath = StripAlias(path, options.AliasPrefix).TrimStart('/');

        if (TryGetVirtualHostBucket(normalizedHost, options, out var virtualBucket))
        {
            if (!TryDecode(trimmedPath, out var virtualKey))
            {
                return false;
            }

            address = virtualKey.Length == 0
                ? new S3BucketAddress(virtualBucket, IsVirtualHostedStyle: true)
                : new S3ObjectAddress(virtualBucket, virtualKey, IsVirtualHostedStyle: true);
            return true;
        }

        if (trimmedPath.Length == 0)
        {
            address = new S3ServiceAddress();
            return true;
        }

        var slash = trimmedPath.IndexOf('/');
        var bucketSegment = slash < 0 ? trimmedPath : trimmedPath[..slash];
        if (!TryDecode(bucketSegment, out var bucket) || bucket.Length == 0)
        {
            return false;
        }

        if (slash < 0)
        {
            address = new S3BucketAddress(bucket, IsVirtualHostedStyle: false);
            return true;
        }

        // A path ending in '/' is a bucket request: AWS clients use it for bucket
        // operations and an empty key would otherwise address an unreachable object.
        if (!TryDecode(trimmedPath[(slash + 1)..], out var key))
        {
            return false;
        }

        address = key.Length == 0
            ? new S3BucketAddress(bucket, IsVirtualHostedStyle: false)
            : new S3ObjectAddress(bucket, key, IsVirtualHostedStyle: false);
        return true;
    }

    private static bool TryGetVirtualHostBucket(string host, S3AddressingOptions options, out string bucket)
    {
        bucket = string.Empty;

        if (options.ForcePathStyle || string.IsNullOrWhiteSpace(options.DomainSuffix) || host.Length == 0)
        {
            return false;
        }

        if (host is "localhost" or "127.0.0.1" or "::1")
        {
            return false;
        }

        var serviceHost = NormalizeHost(options.ServiceHost);
        if (serviceHost.Length > 0 && host == serviceHost)
        {
            return false;
        }

        var suffix = "." + NormalizeHost(options.DomainSuffix).TrimStart('.');
        if (suffix.Length <= 1 || !host.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        bucket = host[..^suffix.Length];
        return bucket.Length > 0;
    }

    private static string StripAlias(string path, string? aliasPrefix)
    {
        if (string.IsNullOrWhiteSpace(aliasPrefix) || aliasPrefix[0] != '/')
        {
            return path;
        }

        var alias = aliasPrefix.TrimEnd('/');
        if (alias.Length == 0 || !path.StartsWith(alias, StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        if (path.Length != alias.Length && path[alias.Length] != '/')
        {
            return path;
        }

        var rest = path[alias.Length..];
        return rest.Length == 0 ? "/" : rest;
    }

    /// <summary>
    /// Drops the port and a trailing root dot so that comparable hosts are bare
    /// lowercase names. IPv6 literals keep their brackets stripped.
    /// </summary>
    private static string NormalizeHost(string host)
    {
        host = host.Trim();

        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            if (close > 0)
            {
                host = host[1..close];
            }
        }
        else if (!host.Contains("::", StringComparison.Ordinal))
        {
            var colon = host.IndexOf(':');
            if (colon >= 0)
            {
                host = host[..colon];
            }
        }

        return host.TrimEnd('.').ToLowerInvariant();
    }

    private static bool TryDecode(string segment, out string value)
    {
        var percent = segment.IndexOf('%');
        if (percent < 0)
        {
            try
            {
                _ = StrictUtf8.GetByteCount(segment);
                value = segment;
                return true;
            }
            catch (EncoderFallbackException)
            {
                value = string.Empty;
                return false;
            }
        }

        // Four bytes per UTF-16 code unit is the worst case, and percent escapes
        // only consume fewer.
        var bytes = new byte[segment.Length * 4];
        var written = 0;
        var literalStart = 0;

        for (var i = 0; i < segment.Length; i++)
        {
            if (segment[i] != '%')
            {
                continue;
            }

            if (!TryEncodeLiteral(segment.AsSpan(literalStart, i - literalStart), bytes, ref written))
            {
                value = string.Empty;
                return false;
            }

            if (i + 2 >= segment.Length)
            {
                value = string.Empty;
                return false;
            }

            var high = HexValue(segment[i + 1]);
            var low = HexValue(segment[i + 2]);
            if (high < 0 || low < 0)
            {
                value = string.Empty;
                return false;
            }

            bytes[written++] = (byte)((high << 4) | low);
            i += 2;
            literalStart = i + 1;
        }

        if (!TryEncodeLiteral(segment.AsSpan(literalStart), bytes, ref written))
        {
            value = string.Empty;
            return false;
        }

        try
        {
            value = StrictUtf8.GetString(bytes, 0, written);
            return true;
        }
        catch (DecoderFallbackException)
        {
            value = string.Empty;
            return false;
        }
    }

    private static bool TryEncodeLiteral(ReadOnlySpan<char> literal, byte[] buffer, ref int written)
    {
        if (literal.IsEmpty)
        {
            return true;
        }

        try
        {
            written += StrictUtf8.GetBytes(literal, buffer.AsSpan(written));
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static int HexValue(char value) => value switch
    {
        >= '0' and <= '9' => value - '0',
        >= 'a' and <= 'f' => value - 'a' + 10,
        >= 'A' and <= 'F' => value - 'A' + 10,
        _ => -1,
    };
}
