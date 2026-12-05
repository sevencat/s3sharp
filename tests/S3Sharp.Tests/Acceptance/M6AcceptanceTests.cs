using System.IO.Compression;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting;
using Xunit;
using Xunit.Abstractions;

namespace S3Sharp.Tests.Acceptance;

/// <summary>
/// The M6 acceptance run for the hosting contract of the console UI: one
/// pre-compressed document served under /s3/admin with a stable ETag, SPA
/// fallback for client routes, and the S3 catch-all left untouched. The same
/// suite also encodes the "no Node needed" guard: when the bundle was not
/// embedded the mount point answers 404 and the suite stays green.
/// </summary>
public sealed class M6AcceptanceTests : IAsyncLifetime
{
    private const string AdminPath = "/s3/admin";
    private const string BundleResource = "S3Sharp.Hosting.Admin.admin.html.gz";
    private const long BundleBudget = 250 * 1024;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m6-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;

    public M6AcceptanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }

                return Task.CompletedTask;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(20);
            }
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task AdminUi_ServesOneGzipDocumentWithStableEtag()
    {
        await using var host = await AdminHost.StartAsync(Path.Combine(_directory, "gzip"));

        using var compressed = await host.GetAsync(AdminPath + "/", gzip: true);

        if (!host.BundleEmbedded)
        {
            // The .NET build must stay green without Node: no bundle, no
            // console, and the rest of the server is unaffected.
            Assert.Equal(HttpStatusCode.NotFound, compressed.StatusCode);
            _output.WriteLine("console bundle not embedded: /s3/admin answered 404 as expected");
            return;
        }

        Assert.Equal(HttpStatusCode.OK, compressed.StatusCode);
        Assert.Equal("gzip", Assert.Single(compressed.Content.Headers.ContentEncoding));
        Assert.Equal("text/html", compressed.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", compressed.Content.Headers.ContentType?.CharSet);
        Assert.Equal("nosniff", Assert.Single(compressed.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-cache", compressed.Headers.CacheControl?.ToString());
        Assert.Contains(
            "Accept-Encoding",
            string.Join(",", compressed.Headers.Vary),
            StringComparison.OrdinalIgnoreCase);

        var etag = compressed.Headers.ETag?.Tag;
        Assert.False(string.IsNullOrEmpty(etag), "the console document must carry an ETag");

        var gzipBytes = await compressed.Content.ReadAsByteArrayAsync();
        Assert.InRange(gzipBytes.Length, 1, (int)BundleBudget - 1);

        var identity = Gunzip(gzipBytes);
        var html = Encoding.UTF8.GetString(identity);

        Assert.StartsWith("<!doctype html", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<div id=\"app\"", html, StringComparison.Ordinal);
        // Single-file build: no external script or stylesheet references.
        Assert.DoesNotContain("<script src=", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link rel=\"stylesheet\"", html, StringComparison.OrdinalIgnoreCase);

        _output.WriteLine(
            $"embedded gzip: {gzipBytes.Length / 1024.0:F1} KiB, "
            + $"identity: {identity.Length / 1024.0:F1} KiB, budget: {BundleBudget / 1024.0:F1} KiB");

        // Conditional GET revalidates without a body.
        using var conditional = new HttpRequestMessage(HttpMethod.Get, AdminPath + "/");
        conditional.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
        conditional.Headers.TryAddWithoutValidation("If-None-Match", etag);

        using var notModified = await host.Http.SendAsync(conditional);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Equal(etag, notModified.Headers.ETag?.Tag);
        Assert.Empty(await notModified.Content.ReadAsByteArrayAsync());

        // A client that cannot take gzip gets the identity copy instead.
        using var plain = await host.GetAsync(AdminPath + "/", gzip: false);
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        var plainBytes = await plain.Content.ReadAsByteArrayAsync();
        Assert.Equal(identity.Length, plainBytes.Length);
        Assert.Equal(Encoding.UTF8.GetString(identity), Encoding.UTF8.GetString(plainBytes));
    }

    [Fact]
    public async Task AdminUi_ServesTheSameDocumentForEveryClientRoute()
    {
        await using var host = await AdminHost.StartAsync(Path.Combine(_directory, "spa"));

        if (!await host.HasBundleAsync())
        {
            return;
        }

        using var root = await host.GetAsync(AdminPath + "/", gzip: true);
        var etag = root.Headers.ETag?.Tag;
        var length = (await root.Content.ReadAsByteArrayAsync()).Length;

        var routes = new[]
        {
            AdminPath + "/dashboard",
            AdminPath + "/buckets",
            AdminPath + "/buckets/demo-bucket/objects?prefix=docs%2F2026%2F",
            AdminPath + "/audit",
            AdminPath + "/settings",
            AdminPath + "/access-keys",
        };

        foreach (var route in routes)
        {
            using var response = await host.GetAsync(route, gzip: true);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(etag, response.Headers.ETag?.Tag);
            Assert.Equal(length, (await response.Content.ReadAsByteArrayAsync()).Length);
        }
    }

    [Fact]
    public async Task AdminUi_RedirectsTheBareMountPointAndRejectsWrites()
    {
        await using var host = await AdminHost.StartAsync(Path.Combine(_directory, "mount"));

        if (!await host.HasBundleAsync())
        {
            return;
        }

        using (var bare = await host.GetAsync(AdminPath, gzip: false))
        {
            Assert.Equal(HttpStatusCode.PermanentRedirect, bare.StatusCode);
            Assert.Equal(AdminPath + "/", bare.Headers.Location?.OriginalString);
        }

        using (var query = await host.GetAsync(AdminPath + "?theme=dark", gzip: false))
        {
            Assert.Equal(HttpStatusCode.PermanentRedirect, query.StatusCode);
            Assert.Equal(AdminPath + "/?theme=dark", query.Headers.Location?.OriginalString);
        }

        using (var head = await host.SendAsync(HttpMethod.Head, AdminPath + "/"))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.True(head.Content.Headers.ContentLength > 0, "HEAD must report the document length");
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        }

        using (var post = await host.SendAsync(HttpMethod.Post, AdminPath + "/"))
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
            Assert.Equal(new[] { "GET", "HEAD" }, post.Content.Headers.Allow);
        }
    }

    [Fact]
    public async Task AdminMountPoint_DoesNotSwallowTheS3DataPlane()
    {
        await using var host = await AdminHost.StartAsync(Path.Combine(_directory, "s3"));

        // /s3/foo is bucket "s3", key "foo": the S3 catch-all answers with its
        // own XML error, never the console document.
        using var response = await host.GetAsync("/s3/foo", gzip: false);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("<Error>", body, StringComparison.Ordinal);
        Assert.Contains("<Code>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<div id=\"app\"", body, StringComparison.Ordinal);

        // And a key that merely starts with the admin prefix as text (not as a
        // path segment) is still data-plane traffic.
        using var sibling = await host.GetAsync("/s3/administrator/notes.txt", gzip: false);
        Assert.Equal(HttpStatusCode.Forbidden, sibling.StatusCode);
    }

    private static byte[] Gunzip(byte[] gzip)
    {
        using var input = new MemoryStream(gzip, writable: false);
        using var decompressor = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(gzip.Length * 4);
        decompressor.CopyTo(output);
        return output.ToArray();
    }

    private sealed class AdminHost : IAsyncDisposable
    {
        private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
        private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";

        private readonly WebApplication _app;
        private readonly HttpClient _http;
        private bool _disposed;

        private AdminHost(WebApplication app, HttpClient http, bool bundleEmbedded)
        {
            _app = app;
            _http = http;
            BundleEmbedded = bundleEmbedded;
        }

        public HttpClient Http => _http;

        /// <summary>Whether this build embedded the console document.</summary>
        public bool BundleEmbedded { get; }

        public static async Task<AdminHost> StartAsync(string directory)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddS3Sharp();

            builder.Services.AddS3SharpStorage(
                new S3SharpStorageOptions
                {
                    DataDirectory = directory,
                    BootstrapAccessKeyId = RootAccessKeyId,
                    BootstrapSecretAccessKey = RootSecretKey,
                });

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

            var baseAddress = new Uri(addresses!.First().TrimEnd('/') + "/");
            return new AdminHost(
                app,
                new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = baseAddress },
                typeof(S3SharpOptions).Assembly
                    .GetManifestResourceNames()
                    .Contains(BundleResource, StringComparer.Ordinal));
        }

        public async Task<bool> HasBundleAsync()
        {
            if (!BundleEmbedded)
            {
                using var missing = await _http.GetAsync(AdminPath + "/");
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
                return false;
            }

            return true;
        }

        public Task<HttpResponseMessage> GetAsync(string path, bool gzip)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (gzip)
            {
                request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            }

            return _http.SendAsync(request);
        }

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path)
        {
            return _http.SendAsync(new HttpRequestMessage(method, path));
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _http.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
