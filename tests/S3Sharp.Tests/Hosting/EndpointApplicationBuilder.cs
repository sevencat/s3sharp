using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// The smallest builder that satisfies both interfaces the dispatcher expects.
/// These tests drive the middleware pipeline directly — no Kestrel, no endpoint
/// execution — so mapped endpoints are recorded and never invoked, which is
/// exactly what the unit-level S3/STS tests need.
/// </summary>
internal sealed class EndpointApplicationBuilder : IApplicationBuilder, IEndpointRouteBuilder
{
    private readonly ApplicationBuilder _inner;

    public EndpointApplicationBuilder(IServiceProvider services)
    {
        _inner = new ApplicationBuilder(services);
    }

    public IServiceProvider ApplicationServices
    {
        get => _inner.ApplicationServices;
        set => _inner.ApplicationServices = value;
    }

    public IDictionary<string, object?> Properties => _inner.Properties;

    public IFeatureCollection ServerFeatures => _inner.ServerFeatures;

    public ICollection<EndpointDataSource> DataSources { get; } = new List<EndpointDataSource>();

    public IServiceProvider ServiceProvider => ApplicationServices;

    public RequestDelegate Build() => _inner.Build();

    public IApplicationBuilder New() => _inner.New();

    public IApplicationBuilder Use(Func<RequestDelegate, RequestDelegate> middleware) => _inner.Use(middleware);

    public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(ServiceProvider);
}
