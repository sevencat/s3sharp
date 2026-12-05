using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace S3Sharp.Hosting;

/// <summary>
/// Registers the embedded console document on endpoint routing. Two routes are
/// needed: the bare mount point (which <see cref="AdminUi"/> answers with a 308
/// to its trailing-slash form) and a catch-all that serves the same document for
/// every client route, so deep links survive a browser refresh.
/// </summary>
internal static class AdminUiEndpoints
{
    /// <summary>
    /// Maps the console mount point and its SPA catch-all. All HTTP methods are
    /// routed to <paramref name="handler"/> on purpose: <see cref="AdminUi"/>
    /// owns the 405 + Allow contract for writes, keeping the endpoint and the
    /// middleware fallback behaviour-identical.
    /// </summary>
    public static IEndpointRouteBuilder MapS3SharpAdminUi(
        this IEndpointRouteBuilder endpoints,
        string path,
        RequestDelegate handler)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(handler);

        endpoints.Map(path, handler);
        endpoints.Map(path + "/{**path}", handler);
        return endpoints;
    }
}
