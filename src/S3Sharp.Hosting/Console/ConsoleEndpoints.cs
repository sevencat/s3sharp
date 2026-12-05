using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace S3Sharp.Hosting;

/// <summary>
/// Registers the console API on endpoint routing. A single catch-all keeps
/// <see cref="ConsoleEndpoint"/>'s own (method, route) table in charge, so its
/// JSON 404/405 contract, CSRF check and body handling are unchanged.
/// </summary>
internal static class ConsoleEndpoints
{
    /// <summary>
    /// Maps the mount point and every path below it to
    /// <paramref name="handler"/> for all HTTP methods on purpose: the console
    /// answers an unknown method itself, with its own <c>Allow</c> header.
    /// </summary>
    public static IEndpointRouteBuilder MapS3SharpConsole(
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
