using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting;
using S3Sharp.Hosting.Console;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Drives the M5f console governance workflow: bucket policy round-trips,
/// lifecycle rules are replaced as a set, versioning reports the data-plane
/// truth, and a read-only account can look but not touch.
/// </summary>
public sealed class ConsoleGovernanceTests : IAsyncLifetime
{
    private const string Admin = "admin";
    private const string Viewer = "viewer";
    private const string Password = "correct horse battery staple";
    private const string Bucket = "governance-bucket";

    private const string ValidPolicy =
        """
        {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":["s3:GetObject"],"Resource":"arn:aws:s3:::governance-bucket/*"}]}
        """;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m5f-" + Guid.NewGuid().ToString("N"));

    private RunningHost _host = null!;
    private TestClient _admin = null!;
    private TestClient _viewer = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _host = await StartAsync(_directory);
        _admin = await LoginAsync(_host.BaseAddress, Admin);
        _viewer = await LoginAsync(_host.BaseAddress, Viewer);
    }

    public async Task DisposeAsync()
    {
        _admin.Http.Dispose();
        _viewer.Http.Dispose();
        await _host.DisposeAsync();
        DeleteDirectory(_directory);
    }

    [Fact]
    public async Task Policy_RejectsMalformedAndRoundTripsTheStoredDocument()
    {
        using var create = await CreateBucketAsync();
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var invalid = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            PolicyPath,
            new { document = "{\"Statement\":" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("malformed_policy", await ReadCodeAsync(invalid));

        using var missing = await SendJsonAsync(_admin, HttpMethod.Put, PolicyPath, new { });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("bad_request", await ReadCodeAsync(missing));

        using var absent = await _admin.Http.GetAsync(PolicyPath);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal("no_such_bucket_policy", await ReadCodeAsync(absent));

        using var put = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            PolicyPath,
            new { document = ValidPolicy });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        Assert.Equal(ValidPolicy, putBody.RootElement.GetProperty("document").GetString());

        using var get = await GetJsonAsync(_admin, PolicyPath);
        Assert.Equal(ValidPolicy, get.RootElement.GetProperty("document").GetString());

        using var detail = await GetJsonAsync(_admin, $"api/console/buckets/{Bucket}");
        Assert.True(detail.RootElement.GetProperty("policyPresent").GetBoolean());

        using var delete = await DeleteAsync(PolicyPath);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        using var afterDelete = await _admin.Http.GetAsync(PolicyPath);
        Assert.Equal(HttpStatusCode.NotFound, afterDelete.StatusCode);
        Assert.Equal("no_such_bucket_policy", await ReadCodeAsync(afterDelete));

        // Clearing an absent policy stays idempotent for a console button.
        using var again = await DeleteAsync(PolicyPath);
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);

        using var missingBucket = await _admin.Http.GetAsync(
            "api/console/buckets/no-such-bucket/policy");
        Assert.Equal(HttpStatusCode.NotFound, missingBucket.StatusCode);
        Assert.Equal("no_such_bucket", await ReadCodeAsync(missingBucket));
    }

    [Fact]
    public async Task Lifecycle_ReplacesTheWholeSetAndSupportsDelete()
    {
        using var create = await CreateBucketAsync();
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var put = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            LifecyclePath,
            new
            {
                rules = new object[]
                {
                    new { id = "alpha", enabled = true, prefix = "logs/", expirationDays = 30 },
                    new
                    {
                        id = "beta",
                        enabled = false,
                        expirationDays = (int?)null,
                        document = "{\"ID\":\"beta\"}",
                    },
                },
            });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var putBody = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        var putRules = putBody.RootElement.GetProperty("rules");
        Assert.Equal(2, putRules.GetArrayLength());

        var alpha = FindRule(putRules, "alpha");
        Assert.True(alpha.GetProperty("enabled").GetBoolean());
        Assert.Equal("logs/", alpha.GetProperty("prefix").GetString());
        Assert.Equal(30, alpha.GetProperty("expirationDays").GetInt32());

        var beta = FindRule(putRules, "beta");
        Assert.False(beta.GetProperty("enabled").GetBoolean());
        Assert.Equal(string.Empty, beta.GetProperty("prefix").GetString());
        Assert.Equal(JsonValueKind.Null, beta.GetProperty("expirationDays").ValueKind);
        Assert.Equal("{\"ID\":\"beta\"}", beta.GetProperty("document").GetString());

        using var get = await GetJsonAsync(_admin, LifecyclePath);
        Assert.Equal(2, get.RootElement.GetProperty("rules").GetArrayLength());

        using var replace = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            LifecyclePath,
            new
            {
                rules = new object[]
                {
                    new { id = "gamma", enabled = true, expirationDays = 7 },
                },
            });
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);

        using var afterReplace = await GetJsonAsync(_admin, LifecyclePath);
        var remaining = afterReplace.RootElement.GetProperty("rules");
        Assert.Single(remaining.EnumerateArray());
        Assert.Equal("gamma", remaining[0].GetProperty("id").GetString());
        Assert.Equal(7, remaining[0].GetProperty("expirationDays").GetInt32());

        using var duplicate = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            LifecyclePath,
            new
            {
                rules = new object[]
                {
                    new { id = "dup", enabled = true },
                    new { id = "dup", enabled = false },
                },
            });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal("bad_request", await ReadCodeAsync(duplicate));

        using var zeroDays = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            LifecyclePath,
            new { rules = new object[] { new { id = "zero", enabled = true, expirationDays = 0 } } });
        Assert.Equal(HttpStatusCode.BadRequest, zeroDays.StatusCode);
        Assert.Equal("bad_request", await ReadCodeAsync(zeroDays));

        using var noEnabled = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            LifecyclePath,
            new { rules = new object[] { new { id = "quiet", expirationDays = 1 } } });
        Assert.Equal(HttpStatusCode.BadRequest, noEnabled.StatusCode);
        Assert.Equal("bad_request", await ReadCodeAsync(noEnabled));

        using var delete = await DeleteAsync(LifecyclePath);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        using var afterDelete = await GetJsonAsync(_admin, LifecyclePath);
        Assert.Empty(afterDelete.RootElement.GetProperty("rules").EnumerateArray());
    }

    [Fact]
    public async Task Versioning_ReportsOffAndRefusesToBeToggled()
    {
        using var create = await CreateBucketAsync();
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var get = await GetJsonAsync(_admin, VersioningPath);
        Assert.Equal("Off", get.RootElement.GetProperty("status").GetString());
        Assert.False(get.RootElement.GetProperty("dataPlaneApplies").GetBoolean());

        using var put = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            VersioningPath,
            new { status = "Enabled" });
        Assert.Equal(HttpStatusCode.MethodNotAllowed, put.StatusCode);
        Assert.Equal("method_not_allowed", await ReadCodeAsync(put));

        using var missing = await _admin.Http.GetAsync(
            "api/console/buckets/no-such-bucket/versioning");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("no_such_bucket", await ReadCodeAsync(missing));
    }

    [Fact]
    public async Task ReadOnlyUserCanReadGovernanceButCannotChangeIt()
    {
        using var create = await CreateBucketAsync();
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var seedPolicy = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            PolicyPath,
            new { document = ValidPolicy });
        Assert.Equal(HttpStatusCode.OK, seedPolicy.StatusCode);

        using var seedRule = await SendJsonAsync(
            _admin,
            HttpMethod.Put,
            LifecyclePath,
            new { rules = new object[] { new { id = "kept", enabled = true, expirationDays = 5 } } });
        Assert.Equal(HttpStatusCode.OK, seedRule.StatusCode);

        using var policy = await GetJsonAsync(_viewer, PolicyPath);
        Assert.Equal(ValidPolicy, policy.RootElement.GetProperty("document").GetString());

        using var lifecycle = await GetJsonAsync(_viewer, LifecyclePath);
        Assert.Single(lifecycle.RootElement.GetProperty("rules").EnumerateArray());

        using var versioning = await GetJsonAsync(_viewer, VersioningPath);
        Assert.Equal("Off", versioning.RootElement.GetProperty("status").GetString());

        using var putPolicy = await SendJsonAsync(
            _viewer,
            HttpMethod.Put,
            PolicyPath,
            new { document = ValidPolicy });
        Assert.Equal(HttpStatusCode.Forbidden, putPolicy.StatusCode);
        Assert.Equal("forbidden", await ReadCodeAsync(putPolicy));

        using var deletePolicy = await SendAsync(_viewer, HttpMethod.Delete, PolicyPath);
        Assert.Equal(HttpStatusCode.Forbidden, deletePolicy.StatusCode);

        using var putLifecycle = await SendJsonAsync(
            _viewer,
            HttpMethod.Put,
            LifecyclePath,
            new { rules = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Forbidden, putLifecycle.StatusCode);

        using var deleteLifecycle = await SendAsync(_viewer, HttpMethod.Delete, LifecyclePath);
        Assert.Equal(HttpStatusCode.Forbidden, deleteLifecycle.StatusCode);

        // Nothing the viewer attempted may have changed the stored state.
        using var stillThere = await GetJsonAsync(_admin, LifecyclePath);
        Assert.Equal(1, stillThere.RootElement.GetProperty("rules").GetArrayLength());
        using var stillPolicy = await GetJsonAsync(_admin, PolicyPath);
        Assert.Equal(ValidPolicy, stillPolicy.RootElement.GetProperty("document").GetString());
    }

    private string PolicyPath => $"api/console/buckets/{Bucket}/policy";

    private string LifecyclePath => $"api/console/buckets/{Bucket}/lifecycle";

    private string VersioningPath => $"api/console/buckets/{Bucket}/versioning";

    private Task<HttpResponseMessage> CreateBucketAsync() => SendJsonAsync(
        _admin,
        HttpMethod.Post,
        "api/console/buckets",
        new { name = Bucket });

    private async Task<RunningHost> StartAsync(string directory)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddS3Sharp(options =>
        {
            options.ConsoleLoginFailureDelay = TimeSpan.Zero;
            options.ConsoleUsers.Add(
                new ConsoleUserOptions { Name = Admin, Password = Password, Role = ConsoleRole.Admin });
            options.ConsoleUsers.Add(
                new ConsoleUserOptions { Name = Viewer, Password = Password, Role = ConsoleRole.ReadOnly });
        });
        builder.Services.AddS3SharpStorage(
            new S3SharpStorageOptions
            {
                DataDirectory = directory,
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
        return new RunningHost(app, baseAddress);
    }

    private static async Task<TestClient> LoginAsync(Uri baseAddress, string userName)
    {
        var cookies = new CookieContainer();
        var http = new HttpClient(
            new HttpClientHandler { CookieContainer = cookies, UseCookies = true })
        {
            BaseAddress = baseAddress,
        };

        var content = new StringContent(
            JsonSerializer.Serialize(new { userName, password = Password }),
            Encoding.UTF8,
            "application/json");
        using var login = await http.PostAsync("api/console/auth/login", content);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var session = await http.GetAsync("api/console/session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);

        return new TestClient(http, cookies);
    }

    private static Task<HttpResponseMessage> SendJsonAsync(
        TestClient client,
        HttpMethod method,
        string path,
        object payload)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add(ConsoleAuthenticationDefaults.CsrfHeaderName, CsrfOf(client));

        return client.Http.SendAsync(request);
    }

    private Task<HttpResponseMessage> SendJsonAsync(
        HttpMethod method,
        string path,
        object payload) => SendJsonAsync(_admin, method, path, payload);

    private static Task<HttpResponseMessage> SendAsync(
        TestClient client,
        HttpMethod method,
        string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(ConsoleAuthenticationDefaults.CsrfHeaderName, CsrfOf(client));

        return client.Http.SendAsync(request);
    }

    private Task<HttpResponseMessage> DeleteAsync(string path) =>
        SendAsync(_admin, HttpMethod.Delete, path);

    private async Task<JsonDocument> GetJsonAsync(TestClient client, string path)
    {
        using var response = await client.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static string CsrfOf(TestClient client) =>
        client.Cookies
            .GetCookies(new Uri(client.Http.BaseAddress!, "api/console/"))[
                ConsoleAuthenticationDefaults.CsrfCookieName]?.Value ?? string.Empty;

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("code").GetString();
    }

    private static JsonElement FindRule(JsonElement rules, string id) =>
        rules.EnumerateArray().Single(rule => rule.GetProperty("id").GetString() == id);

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

    private sealed record TestClient(HttpClient Http, CookieContainer Cookies);

    private sealed class RunningHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public RunningHost(WebApplication app, Uri baseAddress)
        {
            _app = app;
            BaseAddress = baseAddress;
        }

        public Uri BaseAddress { get; }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
