using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace S3Sharp.Hosting;

/// <summary>
/// Serves the console UI from a single pre-compressed HTML document embedded in
/// this assembly. One gzip blob instead of a directory of static files keeps the
/// package to a single resource and lets responses go out without any per-request
/// compression work. A client that does not accept gzip gets an identity copy
/// decompressed once and cached for the lifetime of the process.
/// </summary>
internal sealed class AdminUi
{
    private const string ResourceName = "S3Sharp.Hosting.Admin.admin.html.gz";

    private readonly ILogger<AdminUi> _logger;
    private readonly Lazy<Content?> _content;
    private readonly string _path;

    public AdminUi(IOptions<S3SharpOptions> options, ILogger<AdminUi> logger)
    {
        _logger = logger;
        _path = NormalizePath(options.Value.AdminUiPath);
        _content = new Lazy<Content?>(Load, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The normalized mount point, without a trailing slash.</summary>
    public string Path => _path;

    /// <summary>False when the build did not embed the UI document.</summary>
    public bool IsAvailable => _content.Value is not null;

    public async Task ServeAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;

        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            response.Headers[HeaderNames.Allow] = "GET, HEAD";
            return;
        }

        var content = _content.Value;
        if (content is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (string.Equals(request.Path.Value, _path, StringComparison.OrdinalIgnoreCase))
        {
            response.StatusCode = StatusCodes.Status308PermanentRedirect;
            response.Headers[HeaderNames.Location] = _path + "/" + request.QueryString;
            return;
        }

        response.Headers[HeaderNames.ETag] = content.ETag;
        response.Headers[HeaderNames.CacheControl] = "no-cache";
        response.Headers[HeaderNames.Vary] = HeaderNames.AcceptEncoding;

        if (MatchesIfNoneMatch(request.Headers[HeaderNames.IfNoneMatch], content.ETag))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        var useGzip = AcceptsGzip(request);
        var body = useGzip ? content.Gzip : content.Identity.Value;

        response.ContentType = "text/html; charset=utf-8";
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        if (useGzip)
        {
            response.Headers[HeaderNames.ContentEncoding] = "gzip";
        }

        response.ContentLength = body.Length;

        if (!HttpMethods.IsHead(request.Method))
        {
            await response.Body.WriteAsync(body, context.RequestAborted);
        }
    }

    private Content? Load()
    {
        using var stream = typeof(AdminUi).Assembly.GetManifestResourceStream(ResourceName);
        if (stream is null)
        {
            _logger.LogWarning(
                "The admin UI is enabled but {Resource} is not embedded in {Assembly}; "
                + "{Path} will not be served.",
                ResourceName,
                typeof(AdminUi).Assembly.GetName().Name,
                _path);
            return null;
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return new Content(buffer.ToArray());
    }

    private static bool AcceptsGzip(HttpRequest request)
    {
        foreach (var encoding in request.GetTypedHeaders().AcceptEncoding)
        {
            if (encoding.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase)
                && (encoding.Quality ?? 1D) > 0D)
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesIfNoneMatch(StringValues ifNoneMatch, string etag)
    {
        foreach (var raw in ifNoneMatch)
        {
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            foreach (var token in raw.Split(','))
            {
                var candidate = token.Trim();
                if (candidate == "*")
                {
                    return true;
                }

                if (candidate.StartsWith("W/", StringComparison.Ordinal))
                {
                    candidate = candidate[2..];
                }

                if (candidate.Equals(etag, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] != '/')
        {
            throw new InvalidOperationException(
                $"{nameof(S3SharpOptions.AdminUiPath)} must be an absolute path beginning with '/'.");
        }

        return path.Length > 1 && path.EndsWith('/') ? path.TrimEnd('/') : path;
    }

    private sealed class Content
    {
        public Content(byte[] gzip)
        {
            Gzip = gzip;
            ETag = ComputeETag(gzip);
            Identity = new Lazy<byte[]>(() => Decompress(gzip), LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public byte[] Gzip { get; }

        public string ETag { get; }

        public Lazy<byte[]> Identity { get; }

        private static string ComputeETag(byte[] gzip)
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(gzip, hash);
            return "\"" + Convert.ToHexString(hash[..16]) + "\"";
        }

        private static byte[] Decompress(byte[] gzip)
        {
            using var input = new MemoryStream(gzip, writable: false);
            using var decompressor = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream(gzip.Length * 4);
            decompressor.CopyTo(output);
            return output.ToArray();
        }
    }
}
