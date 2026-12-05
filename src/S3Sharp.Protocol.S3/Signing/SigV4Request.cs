namespace S3Sharp.Protocol.S3.Signing;

/// <summary>
/// A transport-neutral view of the request parts that SigV4 signs.
/// Supply the decoded path and decoded query values; the canonical form re-encodes
/// them per RFC 3986.
/// </summary>
public sealed class SigV4Request
{
    public SigV4Request(
        string method,
        string path,
        IEnumerable<KeyValuePair<string, string>>? query = null,
        IEnumerable<KeyValuePair<string, string>>? headers = null)
    {
        if (string.IsNullOrEmpty(method))
        {
            throw new ArgumentException("A request method is required.", nameof(method));
        }

        if (string.IsNullOrEmpty(path) || path[0] != '/')
        {
            throw new ArgumentException("The path must be absolute and start with '/'.", nameof(path));
        }

        Method = method;
        Path = path;
        Query = query?.ToArray() ?? Array.Empty<KeyValuePair<string, string>>();
        Headers = headers?.ToArray() ?? Array.Empty<KeyValuePair<string, string>>();
    }

    public string Method { get; }

    /// <summary>The decoded absolute path, for example <c>/bucket/a b.txt</c>.</summary>
    public string Path { get; }

    /// <summary>Decoded query parameters in the order the client sent them.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Query { get; }

    /// <summary>Request headers. Header names are compared case-insensitively.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }

    /// <summary>Returns the first value of the named header, or <see langword="null"/>.</summary>
    public string? GetHeader(string name)
    {
        foreach (var header in Headers)
        {
            if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return header.Value;
            }
        }

        return null;
    }

    /// <summary>Returns every value of the named header, in the order supplied.</summary>
    public IReadOnlyList<string> GetHeaderValues(string name)
    {
        List<string>? values = null;
        foreach (var header in Headers)
        {
            if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                (values ??= new List<string>()).Add(header.Value);
            }
        }

        return values ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    /// <summary>Returns the first value of the named query parameter, or <see langword="null"/>.</summary>
    public string? GetQuery(string name)
    {
        foreach (var pair in Query)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }
}
