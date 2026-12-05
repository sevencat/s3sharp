using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting;
using S3Sharp.Hosting.Console;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Drives the M5b console skeleton over a real Kestrel port: the route table
/// answers JSON for every miss, keeps the S3 data plane out of the console
/// prefix, and answers a session-less caller with 401.
/// </summary>
public sealed class ConsoleEndpointTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m5b-" + Guid.NewGuid().ToString("N"));

    private MetadataDatabase _database = null!;
    private MetadataStore _store = null!;
    private XlObjectStore _objects = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });

        await _store.PutAccessKeyAsync(
            new AccessKeyRecord(
                RootAccessKeyId,
                RootSecretKey,
                AccessKeyStatus.Enabled,
                IsRoot: true,
                "m5b-console",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ExpiresAtMs: null));

        _objects = new XlObjectStore(_directory, _store);

        (_app, _http) = await StartAsync();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        await _store.DisposeAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                await Task.Delay(20);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(20);
            }
        }
    }

    [Fact]
    public async Task Ping_IsAnonymousJsonWithARequestId()
    {
        using var response = await _http.GetAsync("api/console/ping");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.TryGetValues("X-S3Sharp-Request-Id", out var ids));
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(ids!)));

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("ok", json.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task UnknownPath_IsJsonNotFound()
    {
        using var response = await _http.GetAsync("api/console/unknown");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("not_found", await ReadCodeAsync(response));
    }

    [Fact]
    public async Task KnownPathWithWrongVerb_IsMethodNotAllowedWithAllow()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/console/session");
        using var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        IEnumerable<string> allow = response.Content.Headers.Allow;
        if (!allow.Any())
        {
            allow = response.Headers.TryGetValues("Allow", out var raw) ? raw : Array.Empty<string>();
        }

        Assert.Equal("GET", Assert.Single(allow));
        Assert.Equal("method_not_allowed", await ReadCodeAsync(response));
    }

    [Fact]
    public async Task ImplementedReadRoutes_RequireASession()
    {
        foreach (var path in new[] { "api/console/overview", "api/console/buckets", "api/console/buckets/photos/objects" })
        {
            using var response = await _http.GetAsync(path);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("unauthorized", await ReadCodeAsync(response));
        }
    }

    [Fact]
    public async Task NonJsonWrite_IsUnsupportedMediaType()
    {
        using var content = new StringContent("bucket=photos", Encoding.UTF8, "text/plain");
        using var response = await _http.PutAsync("api/console/buckets/photos/policy", content);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("unsupported_media_type", await ReadCodeAsync(response));
    }

    [Fact]
    public async Task MalformedJsonWrite_IsBadRequest()
    {
        using var content = new StringContent("{", Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync("api/console/buckets", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_json", await ReadCodeAsync(response));
    }

    [Fact]
    public async Task ReservedApiPath_IsNotAnS3XmlError()
    {
        using var response = await _http.GetAsync("api/unknown");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.NotEqual("application/xml", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("<Error", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignedS3Request_StillReachesTheDataPlane()
    {
        using var s3 = new AmazonS3Client(
            RootAccessKeyId,
            RootSecretKey,
            new AmazonS3Config
            {
                ServiceURL = _http.BaseAddress!.GetLeftPart(UriPartial.Authority),
                ForcePathStyle = true,
                AuthenticationRegion = Region,
                MaxErrorRetry = 0,
            });

        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => s3.GetObjectAsync("missing-bucket", "missing-key"));

        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Equal("NoSuchBucket", error.ErrorCode);
    }

    [Fact]
    public async Task RequireRole_Anonymous_Writes401()
    {
        var context = NewContext();
        var scope = new ConsoleScope(context, user: null, "request-1");

        Assert.Null(await scope.RequireRoleAsync(ConsoleRole.ReadOnly));
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal("unauthorized", await ReadCodeAsync(context));
    }

    [Fact]
    public async Task RequireRole_TooWeak_Writes403()
    {
        var context = NewContext();
        var scope = new ConsoleScope(
            context,
            new ConsoleUser("operator", ConsoleRole.Operator, ConsoleAuthSources.Config),
            "request-2");

        Assert.Null(await scope.RequireRoleAsync(ConsoleRole.Auditor));
        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Equal("forbidden", await ReadCodeAsync(context));
    }

    [Fact]
    public async Task RequireRole_SufficientRole_ReturnsTheScope()
    {
        var context = NewContext();
        var scope = new ConsoleScope(
            context,
            new ConsoleUser("root", ConsoleRole.Admin, ConsoleAuthSources.Config),
            "request-3");

        Assert.Same(scope, await scope.RequireRoleAsync(ConsoleRole.Admin));
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(0, context.Response.Body.Length);
    }

    private async Task<(WebApplication App, HttpClient Http)> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddSingleton(_store);
        builder.Services.AddSingleton(_objects);

        builder.Services.AddS3Sharp();

        var app = builder.Build();
        app.UseS3Sharp();
        await app.StartAsync();

        var addresses = app.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?
            .Addresses;

        Assert.False(
            addresses is null || addresses.Count == 0,
            "Kestrel did not report the address it bound.");

        var http = new HttpClient { BaseAddress = new Uri(addresses!.First().TrimEnd('/') + "/") };
        return (app, http);
    }

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("code").GetString();
    }

    private static DefaultHttpContext NewContext()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string?> ReadCodeAsync(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body);
        return json.RootElement.GetProperty("code").GetString();
    }
}
