using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting;
using S3Sharp.Hosting.Console;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Drives the M5g access-key lifecycle: an admin creates a key, uses it against
/// the data plane, rotates it, and deletes it; the secret is only ever returned
/// by the create and rotate responses.
/// </summary>
public sealed class ConsoleAccessKeyTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string Admin = "admin";
    private const string Password = "correct horse battery staple";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m5g2-" + Guid.NewGuid().ToString("N"));

    private RunningHost _host = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _host = await RunningHost.StartAsync(_directory);
        await _host.LoginAsync();
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        DeleteDirectory(_directory);
    }

    [Fact]
    public async Task CreateReturnsTheSecretOnceAndListNeverCarriesIt()
    {
        using var create = await _host.SendJsonAsync(
            HttpMethod.Post,
            "api/console/access-keys",
            new { description = "ci uploader" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var created = await ReadJsonAsync(create);
        var accessKeyId = created.GetProperty("accessKeyId").GetString();
        var secret = created.GetProperty("secretAccessKey").GetString();

        Assert.Matches("^AKIA[A-Z2-7]{16}$", accessKeyId);
        Assert.Equal(40, secret!.Length);
        Assert.Equal("ci uploader", created.GetProperty("description").GetString());
        Assert.Equal("enabled", created.GetProperty("status").GetString());
        Assert.False(created.GetProperty("isRoot").GetBoolean());
        Assert.True(created.TryGetProperty("createdAt", out _));

        using var list = await _host.GetJsonAsync("api/console/access-keys");
        var key = Assert.Single(
            list.RootElement.EnumerateArray(),
            element => element.GetProperty("accessKeyId").GetString() == accessKeyId);

        Assert.Equal("enabled", key.GetProperty("status").GetString());
        Assert.Equal("ci uploader", key.GetProperty("description").GetString());
        Assert.False(key.TryGetProperty("secretAccessKey", out _));

        // The root key is part of the listing too, and it is flagged as such.
        var root = Assert.Single(
            list.RootElement.EnumerateArray(),
            element => element.GetProperty("accessKeyId").GetString() == RootAccessKeyId);
        Assert.True(root.GetProperty("isRoot").GetBoolean());
        Assert.False(root.TryGetProperty("secretAccessKey", out _));
    }

    [Fact]
    public async Task CreatedKeyDrivesTheDataPlaneAndDeleteInvalidatesIt()
    {
        var (accessKeyId, secret) = await CreateAsync("data-plane");

        using (var s3 = CreateS3Client(accessKeyId, secret))
        {
            await s3.ListBucketsAsync();
        }

        using var deleted = await _host.DeleteAsync($"api/console/access-keys/{accessKeyId}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await deleted.Content.ReadAsStringAsync());

        using (var s3 = CreateS3Client(accessKeyId, secret))
        {
            var denied = await Assert.ThrowsAsync<AmazonS3Exception>(() => s3.ListBucketsAsync());
            Assert.Equal("InvalidAccessKeyId", denied.ErrorCode);
        }

        using var list = await _host.GetJsonAsync("api/console/access-keys");
        Assert.DoesNotContain(
            list.RootElement.EnumerateArray(),
            element => element.GetProperty("accessKeyId").GetString() == accessKeyId);

        using var again = await _host.DeleteAsync($"api/console/access-keys/{accessKeyId}");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal("no_such_access_key", await ReadCodeAsync(again));
    }

    [Fact]
    public async Task RotateReplacesTheSecretInPlace()
    {
        var (accessKeyId, oldSecret) = await CreateAsync("rotate-me");

        using (var s3 = CreateS3Client(accessKeyId, oldSecret))
        {
            await s3.ListBucketsAsync();
        }

        using var rotated = await _host.SendJsonAsync(
            HttpMethod.Post,
            $"api/console/access-keys/{accessKeyId}/rotate",
            new { });
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);

        var rotatedBody = await ReadJsonAsync(rotated);
        Assert.Equal(accessKeyId, rotatedBody.GetProperty("accessKeyId").GetString());
        Assert.False(rotatedBody.GetProperty("isRoot").GetBoolean());

        var newSecret = rotatedBody.GetProperty("secretAccessKey").GetString();
        Assert.Equal(40, newSecret!.Length);
        Assert.NotEqual(oldSecret, newSecret);

        using (var stale = CreateS3Client(accessKeyId, oldSecret))
        {
            // The id still exists, so the request fails the signature check
            // rather than key resolution.
            var denied = await Assert.ThrowsAsync<AmazonS3Exception>(() => stale.ListBucketsAsync());
            Assert.Equal("SignatureDoesNotMatch", denied.ErrorCode);
        }

        using (var fresh = CreateS3Client(accessKeyId, newSecret))
        {
            await fresh.ListBucketsAsync();
        }
    }

    [Fact]
    public async Task UnknownKeyIs404ForDeleteAndRotate()
    {
        using var deleted = await _host.DeleteAsync("api/console/access-keys/AKIAMISSINGKEY0000");
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        Assert.Equal("no_such_access_key", await ReadCodeAsync(deleted));

        using var rotated = await _host.SendJsonAsync(
            HttpMethod.Post,
            "api/console/access-keys/AKIAMISSINGKEY0000/rotate",
            new { });
        Assert.Equal(HttpStatusCode.NotFound, rotated.StatusCode);
        Assert.Equal("no_such_access_key", await ReadCodeAsync(rotated));
    }

    [Fact]
    public async Task RootKeyCannotBeDeletedOrRotated()
    {
        using var deleted = await _host.DeleteAsync($"api/console/access-keys/{RootAccessKeyId}");
        Assert.Equal(HttpStatusCode.Conflict, deleted.StatusCode);
        Assert.Equal("root_key_immutable", await ReadCodeAsync(deleted));

        using var rotated = await _host.SendJsonAsync(
            HttpMethod.Post,
            $"api/console/access-keys/{RootAccessKeyId}/rotate",
            new { });
        Assert.Equal(HttpStatusCode.Conflict, rotated.StatusCode);
        Assert.Equal("root_key_immutable", await ReadCodeAsync(rotated));

        // The root key still authenticates after both refusals.
        using var s3 = CreateS3Client(RootAccessKeyId, RootSecretKey);
        await s3.ListBucketsAsync();
    }

    [Fact]
    public async Task MalformedExpiresAtIsRejected()
    {
        using var response = await _host.SendJsonAsync(
            HttpMethod.Post,
            "api/console/access-keys",
            new { description = "bad-expiry", expiresAt = "next tuesday" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("bad_request", await ReadCodeAsync(response));
    }

    [Fact]
    public async Task NonAdminCannotManageKeys()
    {
        await using var weak = await RunningHost.StartAsync(
            Path.Combine(_directory, "read-only"),
            ConsoleRole.ReadOnly);
        await weak.LoginAsync();

        using var list = await weak.Http.GetAsync("api/console/access-keys");
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        Assert.Equal("forbidden", await ReadCodeAsync(list));

        using var create = await weak.SendJsonAsync(
            HttpMethod.Post,
            "api/console/access-keys",
            new { description = "nope" });
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
    }

    private async Task<(string AccessKeyId, string SecretAccessKey)> CreateAsync(string description)
    {
        using var response = await _host.SendJsonAsync(
            HttpMethod.Post,
            "api/console/access-keys",
            new { description });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await ReadJsonAsync(response);
        return (
            body.GetProperty("accessKeyId").GetString()!,
            body.GetProperty("secretAccessKey").GetString()!);
    }

    private AmazonS3Client CreateS3Client(string accessKeyId, string secret) => new(
        accessKeyId,
        secret,
        new AmazonS3Config
        {
            ServiceURL = _host.BaseAddress.GetLeftPart(UriPartial.Authority),
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
        });

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("code").GetString();
    }

    private static void DeleteDirectory(string directory)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                return;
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
    }

    private sealed class RunningHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;
        private bool _disposed;

        private RunningHost(
            WebApplication app,
            HttpClient http,
            HttpClientHandler handler,
            MetadataStore store,
            Uri baseAddress,
            string dataDirectory)
        {
            _app = app;
            _http = http;
            Handler = handler;
            Store = store;
            BaseAddress = baseAddress;
            DataDirectory = dataDirectory;
        }

        public HttpClient Http => _http;

        public HttpClientHandler Handler { get; }

        public MetadataStore Store { get; }

        public Uri BaseAddress { get; }

        public string DataDirectory { get; }

        public static async Task<RunningHost> StartAsync(
            string directory,
            ConsoleRole role = ConsoleRole.Admin)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddS3Sharp(options =>
            {
                options.ConsoleLoginFailureDelay = TimeSpan.Zero;
                options.ConsoleUsers.Add(
                    new ConsoleUserOptions { Name = Admin, Password = Password, Role = role });
            });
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
            var handler = new HttpClientHandler
            {
                CookieContainer = new CookieContainer(),
                UseCookies = true,
            };
            var http = new HttpClient(handler) { BaseAddress = baseAddress };

            return new RunningHost(
                app,
                http,
                handler,
                app.Services.GetRequiredService<MetadataStore>(),
                baseAddress,
                directory);
        }

        public async Task LoginAsync()
        {
            var content = new StringContent(
                JsonSerializer.Serialize(new { userName = Admin, password = Password }),
                Encoding.UTF8,
                "application/json");
            using var login = await _http.PostAsync("api/console/auth/login", content);

            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        public Task<HttpResponseMessage> DeleteAsync(string path) =>
            SendAsync(HttpMethod.Delete, path);

        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Add(
                ConsoleAuthenticationDefaults.CsrfHeaderName,
                ReadCookie(ConsoleAuthenticationDefaults.CsrfCookieName));

            return _http.SendAsync(request);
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

        public async Task<JsonDocument> GetJsonAsync(string path)
        {
            using var response = await _http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        // Console cookies are scoped to the console mount point, so the
        // container must be asked with a URI inside it.
        private string ReadCookie(string name) =>
            Handler.CookieContainer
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
}
