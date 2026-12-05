using Microsoft.Extensions.DependencyInjection.Extensions;
using S3Sharp.Hosting.Console;

namespace S3Sharp.Hosting;

public static class S3SharpServiceCollectionExtensions
{
    public static IServiceCollection AddS3Sharp(this IServiceCollection services)
    {
        return services.AddS3Sharp(_ => { });
    }

    public static IServiceCollection AddS3Sharp(this IServiceCollection services, Action<S3SharpOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<S3SharpOptions>().Configure(configure);
        services.AddSingleton<AdminUi>();
        services.AddSingleton<ConsoleUserDirectory>();
        services.AddSingleton<ConsoleLoginThrottle>();
        services.AddSingleton<ConsoleEndpoint>();

        // One counter for the whole host: the limiter must be shared by every
        // request, so it lives as a singleton rather than per pipeline branch.
        services.AddSingleton<S3DataPlaneRateLimit>();

        // When console users are configured the console authenticates them
        // itself and needs a cookie scheme; embedded hosts keep their own
        // identity stack untouched. The delegate is applied to a probe so the
        // decision is made at registration time, where services can still be
        // added.
        var probe = new S3SharpOptions();
        configure(probe);
        if (ConsoleAuthenticationDefaults.RequiresCookieSession(probe))
        {
            // Slim hosts do not necessarily register data protection, and the
            // cookie handler cannot work without it.
            services.AddDataProtection();
            services.AddAuthentication(ConsoleAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(ConsoleAuthenticationDefaults.AuthenticationScheme, cookie =>
                {
                    cookie.Cookie.Name = ConsoleAuthenticationDefaults.CookieName;
                    cookie.Cookie.HttpOnly = true;
                    cookie.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
                    cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                    cookie.Cookie.Path = ConsoleAuthenticationDefaults.NormalizePath(probe.ConsolePath);
                    cookie.ExpireTimeSpan = ConsoleAuthenticationDefaults.SessionLifetime(probe.ConsoleSessionHours);
                    cookie.SlidingExpiration = false;
                });

            services.TryAddSingleton<IConsoleUserAccessor, CookieConsoleUserAccessor>();
        }

        // Both seams are replaceable: an embedder that owns identity or IAM
        // calls services.Replace(...) before the host is built.
        services.TryAddSingleton<ICredentialStore, MetadataCredentialStore>();
        services.TryAddSingleton<IConsoleUserAccessor, AnonymousConsoleUserAccessor>();

        // The STS handler takes its clock from DI so tests can pin time; an
        // embedder may register its own TimeProvider before calling AddS3Sharp.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<StsEndpoint>();

        // Resolved lazily by the S3 data plane, so a host without a MetadataStore
        // still starts; only a request that reaches the data plane needs it.
        services.AddSingleton<S3RequestAuthenticator>();
        services.AddSingleton<S3Endpoint>();

        services.AddHostedService<StsSessionCleanupService>();
        services.AddHostedService<AuditRetentionService>();
        return services;
    }
}
