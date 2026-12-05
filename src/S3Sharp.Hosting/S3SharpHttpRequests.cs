using S3Sharp.Protocol.S3.Signing;

namespace S3Sharp.Hosting;

/// <summary>Projects an ASP.NET Core request onto the transport-neutral SigV4 view.</summary>
public static class S3SharpHttpRequests
{
    /// <summary>
    /// Flattens the query string and headers into the pairs SigV4 signs. The path
    /// is already percent-decoded by the server, and repeated query keys stay
    /// repeated so the canonical form sorts and joins them as the client did.
    /// </summary>
    public static SigV4Request ToSigV4Request(this HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var query = new List<KeyValuePair<string, string>>(request.Query.Count);
        foreach (var pair in request.Query)
        {
            foreach (var value in pair.Value)
            {
                query.Add(new(pair.Key, value ?? string.Empty));
            }
        }

        var headers = new List<KeyValuePair<string, string>>(request.Headers.Count);
        foreach (var header in request.Headers)
        {
            foreach (var value in header.Value)
            {
                headers.Add(new(header.Key, value ?? string.Empty));
            }
        }

        var path = request.Path.Value is { Length: > 0 } decodedPath ? decodedPath : "/";
        return new SigV4Request(request.Method, path, query, headers);
    }
}
