using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting;
using S3Sharp.Hosting.Console;
using Xunit;

namespace S3Sharp.Tests.Acceptance;

/// <summary>
/// The M5 acceptance run: the console API on a real Kestrel port in both
/// deployment shapes. Standalone mode signs in, creates a bucket, uploads an
/// object through a presigned URL with a bare <see cref="HttpClient"/>, sees it
/// in the console listing, round-trips a bucket policy, reads the object with
/// the official SDK, then deletes everything. Embedded mode authenticates from
/// a host header instead of a cookie, proving the console works without one.
/// </summary>
public sealed class M5AcceptanceTests : IAsyncLifetime
{
    private const string Admin = "admin";
    private const string Password = "correct horse battery staple";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Region = "us-east-1";
    private const string HostHeader = "X-Test-Console-User";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m5-" + Guid.NewGuid().ToString("N"));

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
    public async Task StandaloneConsole_DrivesPresignedUploadPolicyAndSdkGet()
    {
        const string bucket = "m5-standalone-bucket";
        const string key = "reports/flight.json";
        var payload = Encoding.UTF8.GetBytes("{\"flight\":42}");

        await using var host = await ConsoleHost.StartAsync(
            Path.Combine(_directory, "standalone"),
            embedded: false);
        await host.LoginAsync();

        using (var created = await host.SendJsonAsync(
            HttpMethod.Post,
            "api/console/buckets",
            new { name = bucket }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        using var presign = await host.SendJsonAsync(
            HttpMethod.Post,
            $"api/console/buckets/{bucket}/objects/presign-upload",
            new { key, contentType = "application/json" });
        Assert.Equal(HttpStatusCode.OK, presign.StatusCode);

        var uploadUrl = (await ReadJsonAsync(presign)).GetProperty("url").GetString()!;
        using (var plain = new HttpClient())
        using (var put = await plain.PutAsync(uploadUrl, new ByteArrayContent(payload)))
        {
            Assert.True(
                put.IsSuccessStatusCode,
                $"Presigned PUT failed with {(int)put.StatusCode}: {await put.Content.ReadAsStringAsync()}");
        }

        using (var listing = await host.Http.GetAsync($"api/console/buckets/{bucket}/objects"))
        {
            Assert.Equal(HttpStatusCode.OK, listing.StatusCode);

            var body = await ReadJsonAsync(listing);
            Assert.Contains(
                body.GetProperty("objects").EnumerateArray(),
                entry => entry.GetProperty("key").GetString() == key);
        }

        var policy =
            $$"""
              {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::{{bucket}}/*"}]}
              """;

        using (var putPolicy = await host.SendJsonAsync(
            HttpMethod.Put,
            $"api/console/buckets/{bucket}/policy",
            new { document = policy }))
        {
            Assert.Equal(HttpStatusCode.OK, putPolicy.StatusCode);
            Assert.Equal(policy, (await ReadJsonAsync(putPolicy)).GetProperty("document").GetString());
        }

        using (var getPolicy = await host.Http.GetAsync($"api/console/buckets/{bucket}/policy"))
        {
            Assert.Equal(HttpStatusCode.OK, getPolicy.StatusCode);
            Assert.Equal(policy, (await ReadJsonAsync(getPolicy)).GetProperty("document").GetString());
        }

        using (var s3 = CreateS3Client(host.BaseAddress))
        using (var response = await CallAsync(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }),
            "GetObject after the console writes"))
        using (var buffer = new MemoryStream())
        {
            await response.ResponseStream.CopyToAsync(buffer);
            Assert.Equal(payload, buffer.ToArray());
        }

        using (var deleteObject = await host.SendAsync(
            HttpMethod.Delete,
            $"api/console/buckets/{bucket}/object?key={Uri.EscapeDataString(key)}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleteObject.StatusCode);
        }

        using (var deleteBucket = await host.SendAsync(HttpMethod.Delete, $"api/console/buckets/{bucket}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleteBucket.StatusCode);
        }
    }

    /// <summary>
    /// 嵌入模式: with no configured users the console takes its identity from
    /// the host through <see cref="IConsoleUserAccessor"/>. A request carrying
    /// the host header is authorized, and one without it is anonymous, all
    /// without a single cookie.
    /// </summary>
    [Fact]
    public async Task EmbeddedConsole_AuthorizesFromTheHostWithoutCookies()
    {
        await using var host = await ConsoleHost.StartAsync(
            Path.Combine(_directory, "embedded"),
            embedded: true);

        using (var authorized = new HttpRequestMessage(
            HttpMethod.Get,
            "api/console/buckets"))
        {
            authorized.Headers.Add(HostHeader, Admin);

            using var response = await host.Http.SendAsync(authorized);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var anonymous = await host.Http.GetAsync("api/console/buckets"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal("unauthorized", await ReadCodeAsync(anonymous));
        }
    }

    private static AmazonS3Client CreateS3Client(Uri baseAddress)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = baseAddress.ToString().TrimEnd('/'),
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
            Timeout = TimeSpan.FromMinutes(2),
        };

        // Send the same wire shape a plain S3 client would, without SDK
        // checksum trailers the console flow never asked for.
        config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
        config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;

        return new AmazonS3Client(
            new BasicAWSCredentials(RootAccessKeyId, RootSecretKey),
            config);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("code").GetString();
    }

    private static async Task<T> CallAsync<T>(Func<Task<T>> action, string operation)
    {
        try
        {
            return await action();
        }
        catch (AmazonServiceException exception)
        {
            throw new InvalidOperationException(
                $"{operation} failed: {exception.ErrorCode} ({(int)exception.StatusCode}), "
                + $"request id {exception.RequestId}: {exception.Message}",
                exception);
        }
    }

    /// <summary>
    /// One host in either shape, with the cookie jar and CSRF header a browser
    /// would keep between console calls.
    /// </summary>
    private sealed class ConsoleHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClientHandler _handler;
        private readonly HttpClient _http;
        private bool _disposed;

        private ConsoleHost(
            WebApplication app,
            HttpClientHandler handler,
            HttpClient http,
            Uri baseAddress)
        {
            _app = app;
            _handler = handler;
            _http = http;
            BaseAddress = baseAddress;
        }

        public HttpClient Http => _http;

        public Uri BaseAddress { get; }

        public static async Task<ConsoleHost> StartAsync(string directory, bool embedded)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddS3Sharp(options =>
            {
                options.ConsoleLoginFailureDelay = TimeSpan.Zero;

                if (!embedded)
                {
                    options.ConsoleUsers.Add(
                        new ConsoleUserOptions { Name = Admin, Password = Password, Role = ConsoleRole.Admin });
                }
            });

            builder.Services.AddS3SharpStorage(
                new S3SharpStorageOptions
                {
                    DataDirectory = directory,
                    BootstrapAccessKeyId = RootAccessKeyId,
                    BootstrapSecretAccessKey = RootSecretKey,
                });

            if (embedded)
            {
                // Registered after AddS3Sharp so it wins over the anonymous
                // accessor, the way an embedder replaces the seam.
                builder.Services.AddSingleton<IConsoleUserAccessor>(
                    new HeaderConsoleUserAccessor(HostHeader));
            }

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
            var handler = new HttpClientHandler
            {
                CookieContainer = new CookieContainer(),
                UseCookies = true,
            };

            return new ConsoleHost(
                app,
                handler,
                new HttpClient(handler) { BaseAddress = baseAddress },
                baseAddress);
        }

        public async Task LoginAsync()
        {
            using var content = new StringContent(
                JsonSerializer.Serialize(new { userName = Admin, password = Password }),
                Encoding.UTF8,
                "application/json");
            using var response = await _http.PostAsync("api/console/auth/login", content);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        public Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string path, object payload)
        {
            var request = new HttpRequestMessage(method, path)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(payload),
                    Encoding.UTF8,
                    "application/json"),
            };
            request.Headers.Add(
                ConsoleAuthenticationDefaults.CsrfHeaderName,
                ReadCookie(ConsoleAuthenticationDefaults.CsrfCookieName));

            return _http.SendAsync(request);
        }

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Add(
                ConsoleAuthenticationDefaults.CsrfHeaderName,
                ReadCookie(ConsoleAuthenticationDefaults.CsrfCookieName));

            return _http.SendAsync(request);
        }

        // Console cookies are scoped to the mount point, so the container must
        // be asked with a URI inside it.
        private string ReadCookie(string name) =>
            _handler.CookieContainer
                .GetCookies(new Uri(BaseAddress, "api/console/"))[name]?.Value ?? string.Empty;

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

    private sealed class HeaderConsoleUserAccessor : IConsoleUserAccessor
    {
        private readonly string _headerName;

        public HeaderConsoleUserAccessor(string headerName)
        {
            _headerName = headerName;
        }

        public ValueTask<ConsoleUser?> ResolveAsync(
            HttpContext context,
            CancellationToken cancellationToken = default)
        {
            var name = context.Request.Headers[_headerName].ToString();
            return ValueTask.FromResult(
                string.IsNullOrEmpty(name)
                    ? null
                    : new ConsoleUser(name, ConsoleRole.Admin, ConsoleAuthSources.Host));
        }
    }
}
