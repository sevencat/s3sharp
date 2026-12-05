using System.Net;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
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
/// Drives the M5e console workflow end to end: a signed-in operator creates a
/// bucket, an official AWS SDK client writes into it with the root key, and the
/// console lists, inspects, batch-deletes and finally drops the bucket.
/// </summary>
public sealed class ConsoleBucketTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string Admin = "admin";
    private const string Password = "correct horse battery staple";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Bucket = "console-bucket";
    private const string Key = "notes/hello.txt";
    private const string Body = "console acceptance payload";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m5e-" + Guid.NewGuid().ToString("N"));

    private RunningHost _host = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _host = await StartAsync(_directory);
        await LoginAsync(_host);
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        DeleteDirectory(_directory);
    }

    [Fact]
    public async Task CreateUploadListDetailBatchDeleteAndDropTheBucket()
    {
        using var create = await SendJsonAsync(
            HttpMethod.Post,
            "api/console/buckets",
            new { name = Bucket });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        Assert.Equal(Bucket, created.RootElement.GetProperty("name").GetString());
        Assert.Equal(0, created.RootElement.GetProperty("objectCount").GetInt64());

        using var s3 = CreateS3Client();
        var put = await s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = Bucket,
                Key = Key,
                ContentBody = Body,
                ContentType = "text/plain",
            });

        using var list = await GetJsonAsync($"api/console/buckets/{Bucket}/objects");
        var objects = list.RootElement.GetProperty("objects");
        var summary = Assert.Single(objects.EnumerateArray());
        Assert.Equal(Key, summary.GetProperty("key").GetString());
        Assert.Equal(Encoding.UTF8.GetByteCount(Body), summary.GetProperty("size").GetInt64());
        Assert.Equal(put.ETag.Trim('"'), summary.GetProperty("etag").GetString());
        Assert.Equal("STANDARD", summary.GetProperty("storageClass").GetString());
        Assert.False(list.RootElement.GetProperty("isTruncated").GetBoolean());

        using var detail = await GetJsonAsync(
            $"api/console/buckets/{Bucket}/objects/detail?key={Uri.EscapeDataString(Key)}");
        Assert.Equal(Key, detail.RootElement.GetProperty("key").GetString());
        Assert.Equal("text/plain", detail.RootElement.GetProperty("contentType").GetString());
        Assert.False(detail.RootElement.GetProperty("isDeleteMarker").GetBoolean());
        Assert.Equal(put.ETag.Trim('"'), detail.RootElement.GetProperty("etag").GetString());

        using var versions = await GetJsonAsync($"api/console/buckets/{Bucket}/versions");
        var version = Assert.Single(versions.RootElement.GetProperty("versions").EnumerateArray());
        Assert.Equal(Key, version.GetProperty("key").GetString());
        Assert.True(version.GetProperty("isLatest").GetBoolean());

        using var bucketDetail = await GetJsonAsync($"api/console/buckets/{Bucket}");
        Assert.False(bucketDetail.RootElement.GetProperty("policyPresent").GetBoolean());
        Assert.Equal(0, bucketDetail.RootElement.GetProperty("lifecycleRuleCount").GetInt32());
        Assert.Equal(1, bucketDetail.RootElement.GetProperty("objectCount").GetInt64());

        using var overview = await GetJsonAsync("api/console/overview");
        Assert.Equal(1, overview.RootElement.GetProperty("bucketCount").GetInt32());
        Assert.Equal(1, overview.RootElement.GetProperty("objectCount").GetInt64());
        Assert.Equal(
            Encoding.UTF8.GetByteCount(Body),
            overview.RootElement.GetProperty("totalBytes").GetInt64());

        using var delete = await SendJsonAsync(
            HttpMethod.Post,
            $"api/console/buckets/{Bucket}/objects/batch-delete",
            new { keys = new[] { Key } });
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);

        using var deleteBody = JsonDocument.Parse(await delete.Content.ReadAsStringAsync());
        Assert.Equal(Key, Assert.Single(deleteBody.RootElement.GetProperty("deleted").EnumerateArray()).GetString());
        Assert.Empty(deleteBody.RootElement.GetProperty("errors").EnumerateArray());

        using var afterDelete = await GetJsonAsync($"api/console/buckets/{Bucket}/objects");
        Assert.Empty(afterDelete.RootElement.GetProperty("objects").EnumerateArray());

        using var drop = await DeleteAsync($"api/console/buckets/{Bucket}");
        Assert.Equal(HttpStatusCode.NoContent, drop.StatusCode);
        Assert.Empty(await drop.Content.ReadAsStringAsync());

        using var again = await DeleteAsync($"api/console/buckets/{Bucket}");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal("no_such_bucket", await ReadCodeAsync(again));
    }

    [Fact]
    public async Task ForceDelete_RemovesTheBlobFromTheDataDirectory()
    {
        using var create = await SendJsonAsync(
            HttpMethod.Post,
            "api/console/buckets",
            new { name = Bucket });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var s3 = CreateS3Client();
        await s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = Bucket,
                Key = Key,
                ContentBody = Body,
            });

        var record = await _host.Store.FindObjectAsync(Bucket, Key);
        Assert.NotNull(record);
        Assert.NotNull(record!.BlobPath);

        var blobDirectory = Path.Combine(_host.DataDirectory, record.BlobPath!);
        Assert.True(Directory.Exists(blobDirectory));

        using var drop = await DeleteAsync($"api/console/buckets/{Bucket}?force=true");
        Assert.Equal(HttpStatusCode.NoContent, drop.StatusCode);

        Assert.False(Directory.Exists(blobDirectory));
        Assert.Null(await _host.Store.FindObjectAsync(Bucket, Key));
        Assert.Null(await _host.Store.FindBucketAsync(Bucket));
    }

    [Fact]
    public async Task DroppingANonEmptyBucketWithoutForce_IsAConflict()
    {
        using var create = await SendJsonAsync(
            HttpMethod.Post,
            "api/console/buckets",
            new { name = Bucket });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var s3 = CreateS3Client();
        await s3.PutObjectAsync(
            new PutObjectRequest { BucketName = Bucket, Key = Key, ContentBody = Body });

        using var drop = await DeleteAsync($"api/console/buckets/{Bucket}");

        Assert.Equal(HttpStatusCode.Conflict, drop.StatusCode);
        Assert.Equal("bucket_not_empty", await ReadCodeAsync(drop));
        Assert.NotNull(await _host.Store.FindBucketAsync(Bucket));
    }

    [Fact]
    public async Task DeleteObject_RemovesOneKeyAndThenReportsNoSuchKey()
    {
        using var create = await SendJsonAsync(
            HttpMethod.Post,
            "api/console/buckets",
            new { name = Bucket });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        using var s3 = CreateS3Client();
        foreach (var key in new[] { Key, "keep.txt" })
        {
            await s3.PutObjectAsync(
                new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = Body });
        }

        using var deleted = await DeleteAsync(
            $"api/console/buckets/{Bucket}/object?key={Uri.EscapeDataString(Key)}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using var missing = await DeleteAsync(
            $"api/console/buckets/{Bucket}/object?key={Uri.EscapeDataString(Key)}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("no_such_key", await ReadCodeAsync(missing));

        using var remaining = await GetJsonAsync(
            $"api/console/buckets/{Bucket}/objects/detail?key=keep.txt");
        Assert.Equal("keep.txt", remaining.RootElement.GetProperty("key").GetString());
    }

    [Fact]
    public async Task CreateBucket_RejectsBadNamesAndDuplicates()
    {
        using var invalid = await SendJsonAsync(
            HttpMethod.Post,
            "api/console/buckets",
            new { name = "Not A Bucket" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid_bucket_name", await ReadCodeAsync(invalid));

        using var first = await SendJsonAsync(
            HttpMethod.Post,
            "api/console/buckets",
            new { name = Bucket });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        using var duplicate = await SendJsonAsync(
            HttpMethod.Post,
            "api/console/buckets",
            new { name = Bucket });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("bucket_already_exists", await ReadCodeAsync(duplicate));
    }

    [Fact]
    public async Task AnonymousReadAndOperatorWriteRolesAreEnforced()
    {
        using var anonymous = new HttpClient { BaseAddress = _host.BaseAddress };
        using var overview = await anonymous.GetAsync("api/console/overview");

        Assert.Equal(HttpStatusCode.Unauthorized, overview.StatusCode);
        Assert.Equal("unauthorized", await ReadCodeAsync(overview));

        await using var weak = await StartAsync(
            Path.Combine(_directory, "read-only"),
            ConsoleRole.ReadOnly,
            seedRootKey: false);
        try
        {
            await LoginAsync(weak);

            using var create = await SendJsonAsync(
                HttpMethod.Post,
                "api/console/buckets",
                new { name = "read-only-bucket" },
                weak);
            Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);
            Assert.Equal("forbidden", await ReadCodeAsync(create));

            using var list = await weak.Http.GetAsync("api/console/buckets");
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        }
        finally
        {
            await weak.DisposeAsync();
        }
    }

    private async Task<RunningHost> StartAsync(
        string directory,
        ConsoleRole role = ConsoleRole.Admin,
        bool seedRootKey = true)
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
                BootstrapAccessKeyId = seedRootKey ? RootAccessKeyId : null,
                BootstrapSecretAccessKey = seedRootKey ? RootSecretKey : null,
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

    private static async Task LoginAsync(RunningHost host)
    {
        var content = new StringContent(
            JsonSerializer.Serialize(new { userName = Admin, password = Password }),
            Encoding.UTF8,
            "application/json");
        using var login = await host.Http.PostAsync("api/console/auth/login", content);

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var session = await host.Http.GetAsync("api/console/session");
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
    }

    private Task<HttpResponseMessage> DeleteAsync(string path) => SendAsync(HttpMethod.Delete, path, _host);

    private static Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        RunningHost host)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(
            ConsoleAuthenticationDefaults.CsrfHeaderName,
            ReadCookie(host, ConsoleAuthenticationDefaults.CsrfCookieName));

        return host.Http.SendAsync(request);
    }

    private Task<HttpResponseMessage> SendJsonAsync(HttpMethod method, string path, object payload) =>
        SendJsonAsync(method, path, payload, _host);

    private static Task<HttpResponseMessage> SendJsonAsync(
        HttpMethod method,
        string path,
        object payload,
        RunningHost host)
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
            ReadCookie(host, ConsoleAuthenticationDefaults.CsrfCookieName));

        return host.Http.SendAsync(request);
    }

    private Task<JsonDocument> GetJsonAsync(string path) => GetJsonAsync(path, _host);

    private static async Task<JsonDocument> GetJsonAsync(string path, RunningHost host)
    {
        using var response = await host.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private AmazonS3Client CreateS3Client() => new(
        RootAccessKeyId,
        RootSecretKey,
        new AmazonS3Config
        {
            ServiceURL = _host.BaseAddress.GetLeftPart(UriPartial.Authority),
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
        });

    // Console cookies are scoped to the console mount point, so the container
    // must be asked with a URI inside it.
    private static string ReadCookie(RunningHost host, string name) =>
        host.Handler.CookieContainer
            .GetCookies(new Uri(host.BaseAddress, "api/console/"))[name]?.Value ?? string.Empty;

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

        public RunningHost(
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
