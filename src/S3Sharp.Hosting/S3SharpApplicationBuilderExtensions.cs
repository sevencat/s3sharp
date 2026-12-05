using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using S3Sharp.Hosting.Console;
using S3Sharp.Protocol.S3.Signing;

namespace S3Sharp.Hosting;

public static class S3SharpApplicationBuilderExtensions
{
    /// <summary>
    /// Installs the single-port dispatcher on endpoint routing. The builder must
    /// also be an <see cref="IApplicationBuilder"/> — <c>WebApplication</c> is
    /// both — because the S3 branch is terminal middleware, not an endpoint.
    /// Call this after the host's own middleware and before the host runs; the
    /// S3 branch is a catch-all.
    /// </summary>
    public static IApplicationBuilder UseS3Sharp(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        if (endpoints is not IApplicationBuilder app)
        {
            throw new ArgumentException(
                "UseS3Sharp requires an IEndpointRouteBuilder that is also an IApplicationBuilder; "
                + "call it on the WebApplication itself, not on a bare endpoint route builder.",
                nameof(endpoints));
        }

        var options = app.ApplicationServices.GetRequiredService<IOptions<S3SharpOptions>>().Value;
        var adminUi = app.ApplicationServices.GetRequiredService<AdminUi>();

        // The admin UI, STS and console API are always mounted: they are part of
        // the server, not an optional mode. A build without the embedded UI
        // document still owns the path and answers 404 there.
        endpoints.MapS3SharpAdminUi(adminUi.Path, adminUi.ServeAsync);

        var sts = app.ApplicationServices.GetRequiredService<StsEndpoint>();
        app.UseWhen(
            context => IsStsHeader(context, options.ApiHeaderName) || IsStsByShape(context.Request),
            branch => branch.Run(sts.HandleAsync));

        var console = app.ApplicationServices.GetRequiredService<ConsoleEndpoint>();

        // Only standalone mode registers a cookie scheme; calling
        // UseAuthentication in embedded mode would re-run the embedder's
        // own middleware a second time for no gain.
        if (ConsoleAuthenticationDefaults.RequiresCookieSession(options))
        {
            app.UseAuthentication();
        }

        endpoints.MapS3SharpConsole(console.Path, console.HandleAsync);

        var s3 = app.ApplicationServices.GetRequiredService<S3Endpoint>();
        var rateLimit = app.ApplicationServices.GetRequiredService<S3DataPlaneRateLimit>();
        app.UseWhen(
            context => !IsStsHeader(context, options.ApiHeaderName)
                && !IsReserved(context.Request.Path, options, adminUi, console),
            branch =>
            {
                // Inside the branch, so only the data plane is metered and a
                // rejected request never reaches signature verification.
                branch.Use(rateLimit.InvokeAsync);
                branch.Run(s3.HandleAsync);
            });

        return app;
    }

    /// <summary>
    /// The dispatch header is read inline by the branch predicates. Only its
    /// <c>sts</c> value changes routing; anything else — including an
    /// unsupported value — leaves the request to the data plane, where the
    /// signature check decides.
    /// </summary>
    private static bool IsStsHeader(HttpContext context, string headerName)
    {
        return context.Request.Headers[headerName].ToString()
            .Equals("sts", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// STS is reachable three ways: the explicit header, the <c>/sts</c> path
    /// alias, and a <c>POST /</c> whose SigV4 credential scope names the
    /// <c>sts</c> service — which is exactly how the AWS CLI and the
    /// SecurityToken SDK sign, so no body inspection is needed.
    /// </summary>
    private static bool IsStsByShape(HttpRequest request)
    {
        if (request.Path.StartsWithSegments("/sts", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (request.Path != "/" || !HttpMethods.IsPost(request.Method))
        {
            return false;
        }

        return SigV4CredentialScope.TryParse(request.Headers[HeaderNames.Authorization].ToString(), out var scope)
            && scope.Service.Equals("sts", StringComparison.Ordinal);
    }

    private static bool IsReserved(PathString path, S3SharpOptions options, AdminUi adminUi, ConsoleEndpoint console)
    {
        if (path.StartsWithSegments(adminUi.Path, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (path.StartsWithSegments(console.Path, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        for (var i = 0; i < options.ReservedPathPrefixes.Count; i++)
        {
            if (path.StartsWithSegments(options.ReservedPathPrefixes[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
