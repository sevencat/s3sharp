using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Drives the embedded console document over a real Kestrel port: the mount
/// point redirects to its trailing-slash form, every deep link inside it serves
/// the same pre-compressed document, and validators let a browser skip the body.
/// </summary>
public sealed class AdminUiTests : IAsyncLifetime
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-admin-ui-" + Guid.NewGuid().ToString("N"));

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

        _objects = new XlObjectStore(_directory, _store);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_store);
        builder.Services.AddSingleton(_objects);
        builder.Services.AddS3Sharp();

        _app = builder.Build();
        _app.UseS3Sharp();
        await _app.StartAsync();

        var addresses = _app.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?
            .Addresses;

        Assert.False(
            addresses is null || addresses.Count == 0,
            "Kestrel did not report the address it bound.");

        _http = new HttpClient { BaseAddress = new Uri(addresses!.First().TrimEnd('/') + "/") };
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
    public async Task MountPointWithoutSlash_RedirectsToSlashForm()
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler) { BaseAddress = _http.BaseAddress };
        using var response = await http.GetAsync("s3/admin");

        Assert.Equal(HttpStatusCode.PermanentRedirect, response.StatusCode);
        Assert.Equal("/s3/admin/", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Document_IsGzipHtmlWithAValidator()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "s3/admin/");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        using var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-cache", Assert.Single(response.Headers.GetValues("Cache-Control")));
        Assert.True(response.Headers.ETag is not null, "The document must carry an ETag.");
        Assert.True(response.Headers.ETag!.IsWeak == false);
        Assert.Equal("gzip", Assert.Single(response.Content.Headers.ContentEncoding));

        var body = await response.Content.ReadAsByteArrayAsync();
        Assert.True(body.Length > 2 && body[0] == 0x1F && body[1] == 0x8B, "Expected a gzip body.");

        using var decompressor = new GZipStream(new MemoryStream(body), CompressionMode.Decompress);
        using var reader = new StreamReader(decompressor);
        var html = await reader.ReadToEndAsync();
        Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("id=\"app\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IfNoneMatch_ReturnsNotModified()
    {
        using var first = await _http.GetAsync("s3/admin/");
        var etag = first.Headers.ETag!.ToString();

        using var request = new HttpRequestMessage(HttpMethod.Get, "s3/admin/dashboard");
        request.Headers.TryAddWithoutValidation("If-None-Match", "W/" + etag);
        using var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task DeepLink_ServesTheSameDocument()
    {
        var root = await _http.GetByteArrayAsync("s3/admin/");
        var deep = await _http.GetByteArrayAsync("s3/admin/buckets/photos?prefix=2024/");

        Assert.Equal(root, deep);
    }

    [Fact]
    public async Task ClientWithoutGzip_GetsIdentityHtml()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "s3/admin/");
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        using var response = await _http.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);

        var html = await response.Content.ReadAsStringAsync();
        Assert.StartsWith("<", html);
        Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Head_ReturnsHeadersWithoutBody()
    {
        using var response = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "s3/admin/"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Content.Headers.ContentLength > 0);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task OtherVerbs_AreMethodNotAllowed()
    {
        using var response = await _http.PostAsync("s3/admin/", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task S3BranchOutsideTheMount_StillAnswersXml()
    {
        using var response = await _http.GetAsync("s3/foo");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/xml", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("<Error", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}
