using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting.Console;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Serves the console API under <see cref="S3SharpOptions.ConsolePath"/>: it
/// matches the request against a static table of (method, route) pairs and
/// answers every failure in the console's own JSON dialect, never in S3 XML.
/// </summary>
/// <remarks>
/// Sign-in, session discovery, bucket and object browsing, bucket policy,
/// lifecycle rules, read-only versioning state, access-key lifecycle,
/// single-object presigning and multipart transfers are live. The handler is a
/// singleton and keeps no per-request state.
/// </remarks>
internal sealed partial class ConsoleEndpoint
{
    internal const string RequestIdHeader = "X-S3Sharp-Request-Id";

    private const string LoginRoute = "auth/login";
    private const string LogoutRoute = "auth/logout";
    private const string SessionRoute = "session";

    /// <summary>Methods whose body must be JSON when one is present.</summary>
    private static readonly string[] BodyMethods =
    [
        HttpMethods.Post,
        HttpMethods.Put,
        HttpMethods.Patch,
    ];

    /// <summary>Methods that need a CSRF token; everything but the read verbs.</summary>
    private static readonly string[] UnsafeMethods =
    [
        HttpMethods.Post,
        HttpMethods.Put,
        HttpMethods.Patch,
        HttpMethods.Delete,
    ];

    private static readonly ConsoleRoute[] Routes =
    [
        new(SessionRoute, [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleSessionAsync(dispatch.Context, dispatch.RequestId)),
        new(LoginRoute, [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandleLoginAsync(dispatch.Context, dispatch.Body)),
        new(LogoutRoute, [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandleLogoutAsync(dispatch.Context)),
        new("overview", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleOverviewAsync(dispatch.Scope)),
        new("buckets", [HttpMethods.Get, HttpMethods.Post],
            static (endpoint, dispatch) => HttpMethods.IsPost(dispatch.Context.Request.Method)
                ? endpoint.HandleCreateBucketAsync(dispatch.Scope, dispatch.Body)
                : endpoint.HandleListBucketsAsync(dispatch.Scope)),
        new("buckets/{bucket}", [HttpMethods.Get, HttpMethods.Delete],
            static (endpoint, dispatch) => HttpMethods.IsDelete(dispatch.Context.Request.Method)
                ? endpoint.HandleDeleteBucketAsync(dispatch.Scope, dispatch.Segments[1])
                : endpoint.HandleBucketDetailAsync(dispatch.Scope, dispatch.Segments[1])),
        new("buckets/{bucket}/objects", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleListObjectsAsync(dispatch.Scope, dispatch.Segments[1])),
        new("buckets/{bucket}/objects/detail", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleObjectDetailAsync(dispatch.Scope, dispatch.Segments[1])),
        new("buckets/{bucket}/objects/batch-delete", [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandleBatchDeleteAsync(
                dispatch.Scope,
                dispatch.Segments[1],
                dispatch.Body)),
        new("buckets/{bucket}/object", [HttpMethods.Delete],
            static (endpoint, dispatch) => endpoint.HandleDeleteObjectAsync(dispatch.Scope, dispatch.Segments[1])),
        new("buckets/{bucket}/versions", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleListVersionsAsync(dispatch.Scope, dispatch.Segments[1])),
        new("buckets/{bucket}/policy", [HttpMethods.Get, HttpMethods.Put, HttpMethods.Delete],
            static (endpoint, dispatch) =>
            {
                var bucket = dispatch.Segments[1];
                if (HttpMethods.IsPut(dispatch.Context.Request.Method))
                {
                    return endpoint.HandlePutPolicyAsync(dispatch.Scope, bucket, dispatch.Body);
                }

                return HttpMethods.IsDelete(dispatch.Context.Request.Method)
                    ? endpoint.HandleDeletePolicyAsync(dispatch.Scope, bucket)
                    : endpoint.HandleGetPolicyAsync(dispatch.Scope, bucket);
            }),
        new("buckets/{bucket}/lifecycle", [HttpMethods.Get, HttpMethods.Put, HttpMethods.Delete],
            static (endpoint, dispatch) =>
            {
                var bucket = dispatch.Segments[1];
                if (HttpMethods.IsPut(dispatch.Context.Request.Method))
                {
                    return endpoint.HandlePutLifecycleAsync(dispatch.Scope, bucket, dispatch.Body);
                }

                return HttpMethods.IsDelete(dispatch.Context.Request.Method)
                    ? endpoint.HandleDeleteLifecycleAsync(dispatch.Scope, bucket)
                    : endpoint.HandleGetLifecycleAsync(dispatch.Scope, bucket);
            }),
        new("buckets/{bucket}/versioning", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleGetVersioningAsync(dispatch.Scope, dispatch.Segments[1])),
        new("dashboard-stats", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleDashboardStatsAsync(dispatch.Scope)),
        new("health", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleHealthAsync(dispatch.Scope)),
        new("settings", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleSettingsAsync(dispatch.Scope)),
        new("audit", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleAuditAsync(dispatch.Scope)),
        new("audit/verify", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleAuditVerifyAsync(dispatch.Scope)),
        new("storage-classes", [HttpMethods.Get],
            static (endpoint, dispatch) => endpoint.HandleStorageClassesAsync(dispatch.Scope)),
        new("access-keys", [HttpMethods.Get, HttpMethods.Post],
            static (endpoint, dispatch) => HttpMethods.IsPost(dispatch.Context.Request.Method)
                ? endpoint.HandleCreateAccessKeyAsync(dispatch.Scope, dispatch.Body)
                : endpoint.HandleListAccessKeysAsync(dispatch.Scope)),
        new("access-keys/{accessKeyId}", [HttpMethods.Delete],
            static (endpoint, dispatch) => endpoint.HandleDeleteAccessKeyAsync(dispatch.Scope, dispatch.Segments[1])),
        new("access-keys/{accessKeyId}/rotate", [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandleRotateAccessKeyAsync(dispatch.Scope, dispatch.Segments[1])),
        new("buckets/{bucket}/objects/presign-upload", [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandlePresignAsync(
                dispatch.Scope,
                dispatch.Segments[1],
                dispatch.Body,
                upload: true)),
        new("buckets/{bucket}/objects/presign-download", [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandlePresignAsync(
                dispatch.Scope,
                dispatch.Segments[1],
                dispatch.Body,
                upload: false)),
        new("buckets/{bucket}/multipart", [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandleCreateMultipartAsync(
                dispatch.Scope,
                dispatch.Segments[1],
                dispatch.Body)),
        new("buckets/{bucket}/multipart/{uploadId}/parts/{partNumber}/presign", [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandlePresignPartAsync(
                dispatch.Scope,
                dispatch.Segments[1],
                dispatch.Segments[3],
                dispatch.Segments[5],
                dispatch.Body)),
        new("buckets/{bucket}/multipart/{uploadId}/complete", [HttpMethods.Post],
            static (endpoint, dispatch) => endpoint.HandleCompleteMultipartAsync(
                dispatch.Scope,
                dispatch.Segments[1],
                dispatch.Segments[3],
                dispatch.Body)),
        new("buckets/{bucket}/multipart/{uploadId}", [HttpMethods.Delete],
            static (endpoint, dispatch) => endpoint.HandleAbortMultipartAsync(
                dispatch.Scope,
                dispatch.Segments[1],
                dispatch.Segments[3])),
        new("ping", [HttpMethods.Get], static (_, _) => Task.CompletedTask, isPing: true),
    ];

    private readonly S3SharpOptions _options;
    private readonly string _path;
    private readonly IConsoleUserAccessor _users;
    private readonly ConsoleUserDirectory _directory;
    private readonly ConsoleLoginThrottle _throttle;
    private readonly TimeProvider _time;
    private readonly ILogger<ConsoleEndpoint> _logger;

    public ConsoleEndpoint(
        IOptions<S3SharpOptions> options,
        IConsoleUserAccessor users,
        ConsoleUserDirectory directory,
        ConsoleLoginThrottle throttle,
        TimeProvider time,
        ILogger<ConsoleEndpoint> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(throttle);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options.Value;
        _path = ConsoleAuthenticationDefaults.NormalizePath(_options.ConsolePath);
        _users = users;
        _directory = directory;
        _throttle = throttle;
        _time = time;
        _logger = logger;
    }

    /// <summary>The normalized mount point, without a trailing slash.</summary>
    public string Path => _path;

    public async Task HandleAsync(HttpContext context)
    {
        var requestId = Guid.NewGuid().ToString("N");
        context.Response.Headers[RequestIdHeader] = requestId;

        var segments = SplitPath(context.Request.Path);
        var method = context.Request.Method;

        ConsoleRoute? route = null;
        ConsoleRoute? pathMatch = null;
        foreach (var candidate in Routes)
        {
            if (!candidate.Matches(segments))
            {
                continue;
            }

            pathMatch ??= candidate;
            if (candidate.Allows(method))
            {
                route = candidate;
                break;
            }
        }

        if (route is null)
        {
            if (pathMatch is null)
            {
                await ConsoleJson.WriteErrorAsync(
                    context,
                    new ConsoleApiError(
                        ConsoleErrorCodes.NotFound,
                        $"'{context.Request.Path}' is not a console API route."));
                return;
            }

            var allow = string.Join(", ", pathMatch.Methods);
            context.Response.Headers[HeaderNames.Allow] = allow;
            await ConsoleJson.WriteErrorAsync(
                context,
                new ConsoleApiError(
                    ConsoleErrorCodes.MethodNotAllowed,
                    $"{method} is not allowed here. Allowed: {allow}."));
            return;
        }

        JsonDocument? body = null;
        if (Array.IndexOf(BodyMethods, method) >= 0)
        {
            var (document, error) = await ReadJsonBodyAsync(context, context.RequestAborted);
            if (error is not null)
            {
                await ConsoleJson.WriteErrorAsync(context, error);
                return;
            }

            body = document;
        }

        try
        {
            if (route.IsPing)
            {
                await ConsoleJson.WriteAsync(context, StatusCodes.Status200OK, new PingResponse("ok"));
                return;
            }

            // Login bootstraps the token, so it is the one unsafe route exempt
            // from the check. A cross-site JSON login is already blocked by the
            // same-origin policy and SameSite=Lax, so nothing is lost.
            if (Array.IndexOf(UnsafeMethods, method) >= 0
                && !route.Name.Equals(LoginRoute, StringComparison.Ordinal)
                && !ConsoleCsrf.Validate(context))
            {
                await ConsoleJson.WriteErrorAsync(
                    context,
                    new ConsoleApiError(
                        ConsoleErrorCodes.CsrfTokenMissing,
                        $"Send the {ConsoleAuthenticationDefaults.CsrfCookieName} cookie value in " +
                        $"{ConsoleAuthenticationDefaults.CsrfHeaderName}."));
                return;
            }

            var scope = new ConsoleScope(
                context,
                await _users.ResolveAsync(context, context.RequestAborted),
                requestId);

            await route.Handler(
                this,
                new ConsoleDispatch(context, requestId, body, scope, segments));
        }
        finally
        {
            body?.Dispose();
        }
    }

    private async Task HandleLoginAsync(HttpContext context, JsonDocument? body)
    {
        if (_directory.IsEmpty)
        {
            await ConsoleJson.WriteErrorAsync(
                context,
                new ConsoleApiError(
                    ConsoleErrorCodes.ConsoleNotConfigured,
                    "No console users are configured. Set S3Sharp:ConsoleUsers or the host's environment variables."));
            return;
        }

        var userName = ReadString(body, "userName");
        var password = ReadString(body, "password");
        if (string.IsNullOrEmpty(userName) || string.IsNullOrEmpty(password))
        {
            await ConsoleJson.WriteErrorAsync(
                context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "The body must contain non-empty userName and password strings."));
            return;
        }

        var remoteAddress = context.Connection.RemoteIpAddress?.ToString();
        var retryAfter = _throttle.RetryAfter(userName, remoteAddress, _options);
        if (retryAfter is not null)
        {
            context.Response.Headers[HeaderNames.RetryAfter] = Math.Max(
                    1,
                    (int)Math.Ceiling(retryAfter.Value.TotalSeconds))
                .ToString(CultureInfo.InvariantCulture);
            await AuditAsync(context, userName, "console.login.locked", StatusCodes.Status429TooManyRequests, remoteAddress);
            await ConsoleJson.WriteErrorAsync(
                context,
                new ConsoleApiError(
                    ConsoleErrorCodes.TooManyRequests,
                    "Too many failed sign-ins for this name and address. Wait and try again."));
            return;
        }

        if (!_directory.VerifyPassword(userName, password))
        {
            _throttle.RecordFailure(userName, remoteAddress, _options);
            await AuditAsync(context, userName, "console.login.failed", StatusCodes.Status401Unauthorized, remoteAddress);
            await DelayFailureAsync(context);
            await ConsoleJson.WriteErrorAsync(
                context,
                new ConsoleApiError(
                    ConsoleErrorCodes.InvalidCredentials,
                    "The user name or password is incorrect."));
            return;
        }

        _throttle.Clear(userName, remoteAddress);

        var user = _directory.Find(userName)!;
        var stamp = _directory.StampOf(userName)!;
        var lifetime = ConsoleAuthenticationDefaults.SessionLifetime(_options.ConsoleSessionHours);
        var now = _time.GetUtcNow();

        var identity = new ClaimsIdentity(
            [
                new Claim(ConsoleClaimTypes.Name, user.Name),
                new Claim(ConsoleClaimTypes.Role, user.Role.ToString()),
                new Claim(ConsoleClaimTypes.SecurityStamp, stamp),
                new Claim(ConsoleClaimTypes.Source, ConsoleAuthSources.Config),
            ],
            ConsoleAuthenticationDefaults.AuthenticationScheme);

        await context.SignInAsync(
            ConsoleAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties
            {
                IsPersistent = false,
                IssuedUtc = now,
                ExpiresUtc = now.Add(lifetime),
            });

        // Rotate the token on success so a value planted before sign-in cannot
        // be replayed against the authenticated session.
        ConsoleCsrf.WriteCookie(context, _options, ConsoleCsrf.NewToken());
        await AuditAsync(context, user.Name, "console.login", StatusCodes.Status200OK, remoteAddress);
        await ConsoleJson.WriteAsync(
            context,
            StatusCodes.Status200OK,
            new LoginResponse(user.Name, user.Role));
    }

    private async Task HandleLogoutAsync(HttpContext context)
    {
        var user = await _users.ResolveAsync(context, context.RequestAborted);
        if (ConsoleAuthenticationDefaults.RequiresCookieSession(_options))
        {
            await context.SignOutAsync(ConsoleAuthenticationDefaults.AuthenticationScheme);
        }

        ConsoleCsrf.DeleteCookie(context, _options);
        await AuditAsync(
            context,
            user?.Name,
            "console.logout",
            StatusCodes.Status204NoContent,
            context.Connection.RemoteIpAddress?.ToString());
        context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandleSessionAsync(HttpContext context, string requestId)
    {
        var scope = new ConsoleScope(
            context,
            await _users.ResolveAsync(context, context.RequestAborted),
            requestId);

        if (scope.User is null)
        {
            await ConsoleJson.WriteErrorAsync(
                context,
                new ConsoleApiError(ConsoleErrorCodes.Unauthorized, "Sign in to use the console API."));
            return;
        }

        var csrfToken = ConsoleCsrf.EnsureCookie(context, _options);
        await ConsoleJson.WriteAsync(
            context,
            StatusCodes.Status200OK,
            new SessionResponse(scope.User.Name, scope.User.Role, scope.User.AuthSource, csrfToken));
    }

    private Task DelayFailureAsync(HttpContext context)
    {
        var delay = _options.ConsoleLoginFailureDelay;
        if (delay <= TimeSpan.Zero)
        {
            return Task.CompletedTask;
        }

        return Task.Delay(delay, context.RequestAborted);
    }

    /// <summary>
    /// Audit rows are best-effort: a console without a metadata store, or a
    /// failing insert, must not turn a sign-in attempt into a 500.
    /// </summary>
    private async Task AuditAsync(
        HttpContext context,
        string? actor,
        string action,
        int statusCode,
        string? remoteAddress)
    {
        var store = context.RequestServices.GetService<IMetadataStore>();
        if (store is null)
        {
            return;
        }

        var record = new AuditEventRecord(
            Id: null,
            OccurredAtMs: _time.GetUtcNow().ToUnixTimeMilliseconds(),
            Actor: actor,
            Action: action,
            Bucket: null,
            Key: null,
            StatusCode: statusCode,
            RemoteAddress: remoteAddress,
            DetailJson: null);

        try
        {
            await store.AppendAuditEventAsync(record, context.RequestAborted);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Could not append the {Action} audit event.", action);
        }
    }

    private string[] SplitPath(PathString path)
    {
        var value = path.Value ?? string.Empty;
        if (value.Length <= _path.Length)
        {
            return [];
        }

        return value[_path.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Parses a present JSON body once and hands the document to the handler.
    /// The document is disposed after dispatch, so nothing downstream may keep
    /// a reference to it.
    /// </summary>
    private static async Task<(JsonDocument? Document, ConsoleApiError? Error)> ReadJsonBodyAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (!HasBody(request))
        {
            return (null, null);
        }

        if (!IsJsonContentType(request.ContentType))
        {
            return (null, new ConsoleApiError(
                ConsoleErrorCodes.UnsupportedMediaType,
                "The request body must be application/json."));
        }

        try
        {
            var document = await JsonDocument.ParseAsync(
                request.Body,
                cancellationToken: cancellationToken);
            return (document, null);
        }
        catch (JsonException)
        {
            return (null, new ConsoleApiError(ConsoleErrorCodes.InvalidJson, "The request body is not valid JSON."));
        }
    }

    /// <summary>Reads a string property, matching names the way web defaults do.</summary>
    private static string? ReadString(JsonDocument? body, string name)
    {
        if (body is null || body.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in body.RootElement.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    private static bool HasBody(HttpRequest request) =>
        request.ContentLength is > 0
        || request.Headers.ContainsKey(HeaderNames.TransferEncoding);

    private static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            return false;
        }

        var mediaType = contentType.Split(';', 2)[0].Trim();
        return mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record PingResponse(string Status);

    private sealed record LoginResponse(string Name, ConsoleRole Role);

    private sealed record SessionResponse(string Name, ConsoleRole Role, string AuthSource, string CsrfToken);

    /// <summary>
    /// Everything a route handler needs, so the route table can carry the
    /// dispatch target directly instead of a <c>switch</c> on the route name.
    /// </summary>
    private readonly struct ConsoleDispatch
    {
        public ConsoleDispatch(
            HttpContext context,
            string requestId,
            JsonDocument? body,
            ConsoleScope scope,
            string[] segments)
        {
            Context = context;
            RequestId = requestId;
            Body = body;
            Scope = scope;
            Segments = segments;
        }

        public HttpContext Context { get; }

        public string RequestId { get; }

        public JsonDocument? Body { get; }

        public ConsoleScope Scope { get; }

        public string[] Segments { get; }
    }

    private delegate Task ConsoleHandler(ConsoleEndpoint endpoint, ConsoleDispatch dispatch);

    private sealed class ConsoleRoute
    {
        public ConsoleRoute(string template, string[] methods, ConsoleHandler handler, bool isPing = false)
        {
            ArgumentNullException.ThrowIfNull(handler);

            Name = template;
            Template = template.Split('/', StringSplitOptions.RemoveEmptyEntries);
            Methods = methods;
            Handler = handler;
            IsPing = isPing;
        }

        public string Name { get; }

        public string[] Template { get; }

        public string[] Methods { get; }

        public ConsoleHandler Handler { get; }

        public bool IsPing { get; }

        public bool Matches(string[] segments)
        {
            if (segments.Length != Template.Length)
            {
                return false;
            }

            for (var i = 0; i < Template.Length; i++)
            {
                var part = Template[i];
                if (part.Length > 2 && part[0] == '{' && part[^1] == '}')
                {
                    continue;
                }

                if (!part.Equals(segments[i], StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        public bool Allows(string method) => Array.Exists(
            Methods,
            candidate => candidate.Equals(method, StringComparison.OrdinalIgnoreCase));
    }
}
