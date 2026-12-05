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
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Drives the M6d read-only operations surface over a real Kestrel port: the
/// seven GET endpoints answer stable JSON for an auditor, reject anonymous
/// callers with 401 and every other role with 403, and the audit timeline pages
/// by its (occurredAt, id) cursor without gaps or repeats.
/// </summary>
public sealed class ConsoleOperationsTests : IAsyncLifetime
{
    private const string Admin = "admin";
    private const string Auditor = "auditor";
    private const string Operator = "operator";
    private const string Viewer = "viewer";
    private const string Password = "correct horse battery staple";
    private const string Bucket = "ops-bucket";

    /// <summary>Every route shipped by M6d; all are GET and all need the auditor role.</summary>
    private static readonly string[] ReadRoutes =
    [
        "api/console/dashboard-stats",
        "api/console/health",
        "api/console/settings",
        "api/console/audit",
        "api/console/audit/verify",
        "api/console/storage-classes",
    ];

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m6d-" + Guid.NewGuid().ToString("N"));

    private RunningHost _host = null!;
    private TestClient _admin = null!;
    private TestClient _auditor = null!;
    private TestClient _operator = null!;
    private TestClient _viewer = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _host = await StartAsync(_directory);

        // Seed a bucket and two object versions before any client signs in, so the
        // aggregate endpoints have something real to describe.
        var store = _host.Services.GetRequiredService<IMetadataStore>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await store.CreateBucketAsync(new BucketRecord(Bucket, "owner-1", now, BucketVersioning.Off, false));
        await store.PutObjectAsync(new ObjectRecord(
            Bucket, "docs/a.txt", "v1", IsLatest: true, IsDeleteMarker: false, Size: 10, ETag: "etag-a",
            LastModifiedMs: now, ContentType: "text/plain", StorageClass: "STANDARD", MetadataJson: "{}",
            OwnerId: "owner-1", BlobPath: "blobs/a"));
        await store.PutObjectAsync(new ObjectRecord(
            Bucket, "docs/b.txt", "v1", IsLatest: true, IsDeleteMarker: false, Size: 20, ETag: "etag-b",
            LastModifiedMs: now, ContentType: "text/plain", StorageClass: "GLACIER", MetadataJson: "{}",
            OwnerId: "owner-1", BlobPath: "blobs/b"));

        var baseMs = now - 60_000;
        for (var i = 0; i < 5; i++)
        {
            await store.AppendAuditEventAsync(new AuditEventRecord(
                Id: null,
                OccurredAtMs: baseMs + i,
                Actor: "seed",
                Action: $"ops.seed.{i}",
                Bucket: Bucket,
                Key: null,
                StatusCode: 200,
                RemoteAddress: null,
                DetailJson: null));
        }

        _admin = await LoginAsync(_host.BaseAddress, Admin);
        _auditor = await LoginAsync(_host.BaseAddress, Auditor);
        _operator = await LoginAsync(_host.BaseAddress, Operator);
        _viewer = await LoginAsync(_host.BaseAddress, Viewer);
    }

    public async Task DisposeAsync()
    {
        _admin.Http.Dispose();
        _auditor.Http.Dispose();
        _operator.Http.Dispose();
        _viewer.Http.Dispose();
        await _host.DisposeAsync();
        DeleteDirectory(_directory);
    }

    [Fact]
    public async Task ReadRoutes_ReturnStableJsonForAnAuditor()
    {
        using var stats = await GetJsonAsync(_auditor, "api/console/dashboard-stats");
        Assert.Equal(1, stats.RootElement.GetProperty("bucketCount").GetInt32());
        Assert.Equal(2, stats.RootElement.GetProperty("objectCount").GetInt64());
        Assert.Equal(30, stats.RootElement.GetProperty("totalBytes").GetInt64());
        Assert.Equal(2, stats.RootElement.GetProperty("versionCount").GetInt64());
        Assert.False(stats.RootElement.GetProperty("versionsTruncated").GetBoolean());
        Assert.Equal(0, stats.RootElement.GetProperty("deleteMarkerCount").GetInt64());
        Assert.False(string.IsNullOrEmpty(stats.RootElement.GetProperty("version").GetString()));
        Assert.Equal(JsonValueKind.String, stats.RootElement.GetProperty("generatedAt").ValueKind);

        var classes = stats.RootElement.GetProperty("storageClasses").EnumerateArray().ToArray();
        Assert.Equal(2, classes.Length);
        Assert.Contains(classes, row => row.GetProperty("name").GetString() == "STANDARD"
            && row.GetProperty("objectCount").GetInt64() == 1
            && row.GetProperty("totalBytes").GetInt64() == 10);
        Assert.Contains(classes, row => row.GetProperty("name").GetString() == "GLACIER");

        var largest = stats.RootElement.GetProperty("largestBuckets").EnumerateArray().ToArray();
        var bucketRow = Assert.Single(largest);
        Assert.Equal(Bucket, bucketRow.GetProperty("name").GetString());
        Assert.Equal(2, bucketRow.GetProperty("objectCount").GetInt64());
        Assert.Equal(30, bucketRow.GetProperty("totalBytes").GetInt64());

        using var health = await GetJsonAsync(_auditor, "api/console/health");
        Assert.Equal("healthy", health.RootElement.GetProperty("status").GetString());
        var checks = health.RootElement.GetProperty("checks").EnumerateArray()
            .Select(check => check.GetProperty("name").GetString())
            .ToArray();
        Assert.Contains("metadata", checks);

        using var settings = await GetJsonAsync(_auditor, "api/console/settings");
        Assert.False(string.IsNullOrEmpty(settings.RootElement.GetProperty("version").GetString()));
        Assert.True(settings.RootElement.GetProperty("adminUi").TryGetProperty("path", out _));
        Assert.True(settings.RootElement.GetProperty("console").TryGetProperty("sessionHours", out _));
        Assert.Equal(JsonValueKind.Array, settings.RootElement.GetProperty("reservedPathPrefixes").ValueKind);

        using var storageClasses = await GetJsonAsync(_auditor, "api/console/storage-classes");
        Assert.Equal("STANDARD", storageClasses.RootElement.GetProperty("defaultClass").GetString());
        Assert.False(storageClasses.RootElement.GetProperty("tieringSupported").GetBoolean());
        Assert.Equal(2, storageClasses.RootElement.GetProperty("classes").GetArrayLength());
        Assert.False(storageClasses.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task ReadRoutes_RejectAnonymousCallersWith401()
    {
        using var anonymous = new HttpClient { BaseAddress = _host.BaseAddress };

        foreach (var path in ReadRoutes)
        {
            using var response = await anonymous.GetAsync(path);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("unauthorized", await ReadCodeAsync(response));
        }
    }

    [Fact]
    public async Task ReadRoutes_RejectRolesWithoutAuditorAccessWith403()
    {
        foreach (var client in new[] { _viewer, _operator })
        {
            foreach (var path in ReadRoutes)
            {
                using var response = await client.Http.GetAsync(path);

                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Equal("forbidden", await ReadCodeAsync(response));
            }
        }
    }

    [Fact]
    public async Task AuditPages_WalkNewestFirstWithoutGapsOrRepeats()
    {
        var store = _host.Services.GetRequiredService<IMetadataStore>();
        var expected = await store.ListAuditEventsDescendingAsync(
            long.MaxValue,
            long.MaxValue,
            limit: 1000);
        Assert.True(expected.Count > 2, "The test needs more audit rows than one page.");

        var seen = new List<long>();
        long? beforeMs = null;
        long? beforeId = null;

        while (true)
        {
            var query = "api/console/audit?limit=2";
            if (beforeMs is not null && beforeId is not null)
            {
                query += $"&beforeMs={beforeMs.Value}&beforeId={beforeId.Value}";
            }

            using var json = await GetJsonAsync(_auditor, query);
            var root = json.RootElement;
            var events = root.GetProperty("events").EnumerateArray().ToArray();
            Assert.InRange(events.Length, 1, 2);

            seen.AddRange(events.Select(row => row.GetProperty("id").GetInt64()));

            if (!root.GetProperty("hasMore").GetBoolean())
            {
                break;
            }

            beforeMs = root.GetProperty("nextBeforeMs").GetInt64();
            beforeId = root.GetProperty("nextBeforeId").GetInt64();
        }

        Assert.Equal(expected.Count, seen.Count);
        Assert.Equal(expected.Select(row => row.Id!.Value), seen);
        Assert.Equal(seen.Count, seen.Distinct().Count());
    }

    [Fact]
    public async Task AuditVerify_ReportsAHealthyTimeline()
    {
        var store = _host.Services.GetRequiredService<IMetadataStore>();
        var expected = await store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue, limit: 1000);

        using var json = await GetJsonAsync(_auditor, "api/console/audit/verify");
        var root = json.RootElement;

        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(expected.Count, root.GetProperty("checkedEvents").GetInt32());
        Assert.Equal(0, root.GetProperty("invalidEvents").GetInt32());
        Assert.False(root.GetProperty("truncated").GetBoolean());
        Assert.Equal(expected[^1].Id, root.GetProperty("oldestId").GetInt64());
        Assert.Equal(expected[0].Id, root.GetProperty("newestId").GetInt64());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("note").GetString()));
    }

    [Fact]
    public async Task AuditPage_ClampsTheLimitToTheAllowedRange()
    {
        using var json = await GetJsonAsync(_auditor, "api/console/audit?limit=0");
        var events = json.RootElement.GetProperty("events").EnumerateArray().ToArray();

        // A zero or negative limit is clamped up to one row rather than returning an empty page.
        Assert.Single(events);
        Assert.True(json.RootElement.GetProperty("hasMore").GetBoolean());
    }

    /// <summary>
    /// Trimming deletes only the rows outside the window; the timeline and the
    /// consistency check keep working on what remains, so the oldest id is
    /// allowed to jump.
    /// </summary>
    [Fact]
    public async Task AuditRetention_TrimKeepsTheTimelineAndVerifyHealthy()
    {
        var store = _host.Services.GetRequiredService<IMetadataStore>();
        var cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            - (long)TimeSpan.FromDays(30).TotalMilliseconds;

        for (var i = 0; i < 3; i++)
        {
            await store.AppendAuditEventAsync(new AuditEventRecord(
                Id: null,
                OccurredAtMs: cutoff - 1_000 - i,
                Actor: "seed",
                Action: $"audit.retention.expired.{i}",
                Bucket: Bucket,
                Key: null,
                StatusCode: 200,
                RemoteAddress: null,
                DetailJson: null));
        }

        var before = await store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue, limit: 1000);
        Assert.Equal(3, await store.TrimAuditEventsAsync(cutoff, keepAtLeast: 0));

        var expected = await store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue, limit: 1000);
        Assert.Equal(before.Count - 3, expected.Count);

        using var page = await GetJsonAsync(_auditor, "api/console/audit?limit=1000");
        var actions = page.RootElement.GetProperty("events").EnumerateArray()
            .Select(row => row.GetProperty("action").GetString())
            .ToArray();
        Assert.Equal(expected.Select(row => row.Action), actions);

        using var verify = await GetJsonAsync(_auditor, "api/console/audit/verify");
        var root = verify.RootElement;
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(expected.Count, root.GetProperty("checkedEvents").GetInt32());
        Assert.Equal(0, root.GetProperty("invalidEvents").GetInt32());
        Assert.Equal(expected[^1].Id, root.GetProperty("oldestId").GetInt64());
        Assert.Equal(expected[0].Id, root.GetProperty("newestId").GetInt64());
    }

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
                new ConsoleUserOptions { Name = Auditor, Password = Password, Role = ConsoleRole.Auditor });
            options.ConsoleUsers.Add(
                new ConsoleUserOptions { Name = Operator, Password = Password, Role = ConsoleRole.Operator });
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
        return new RunningHost(app, app.Services, baseAddress);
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

        return new TestClient(http, cookies);
    }

    private static async Task<JsonDocument> GetJsonAsync(TestClient client, string path)
    {
        using var response = await client.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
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

    private sealed record TestClient(HttpClient Http, CookieContainer Cookies);

    private sealed class RunningHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public RunningHost(WebApplication app, IServiceProvider services, Uri baseAddress)
        {
            _app = app;
            Services = services;
            BaseAddress = baseAddress;
        }

        public IServiceProvider Services { get; }

        public Uri BaseAddress { get; }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
