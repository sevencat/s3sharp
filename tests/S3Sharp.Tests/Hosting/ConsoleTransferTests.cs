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
/// Drives single-object presigned transfers: the console signs an upload and a
/// download URL, a plain <see cref="HttpClient"/> uses them without any
/// Authorization header, and tampered URLs are refused.
/// </summary>
public sealed class ConsoleTransferTests : IAsyncLifetime
{
    private const string Admin = "admin";
    private const string Password = "correct horse battery staple";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Bucket = "presign-bucket";
    private const string Key = "notes/hello.txt";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m5g3-" + Guid.NewGuid().ToString("N"));

    private RunningHost _host = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _host = await RunningHost.StartAsync(_directory);
        await _host.LoginAsync();
        await _host.CreateBucketAsync(Bucket);
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        DeleteDirectory(_directory);
    }

    [Fact]
    public async Task PresignedUploadThenDownloadRoundTripsTheBytes()
    {
        var payload = Encoding.UTF8.GetBytes("presigned transfer payload");

        using var upload = await _host.PresignAsync("presign-upload", new
        {
            key = Key,
            contentType = "text/plain",
        });
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);

        var uploadBody = await ReadJsonAsync(upload);
        Assert.Equal("PUT", uploadBody.GetProperty("method").GetString());
        Assert.Equal(3600, uploadBody.GetProperty("expiresSeconds").GetInt32());
        Assert.Equal("text/plain", uploadBody.GetProperty("contentType").GetString());
        var uploadUrl = uploadBody.GetProperty("url").GetString()!;
        Assert.Contains("X-Amz-Signature=", uploadUrl, StringComparison.Ordinal);

        using (var plain = new HttpClient())
        {
            var content = new ByteArrayContent(payload);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
            using var put = await plain.PutAsync(uploadUrl, content);
            Assert.True(
                put.IsSuccessStatusCode,
                $"PUT failed with {(int)put.StatusCode}: {await put.Content.ReadAsStringAsync()}");
        }

        using var download = await _host.PresignAsync("presign-download", new { key = Key });
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);

        var downloadBody = await ReadJsonAsync(download);
        Assert.Equal("GET", downloadBody.GetProperty("method").GetString());
        Assert.Equal(3600, downloadBody.GetProperty("expiresSeconds").GetInt32());
        Assert.False(downloadBody.TryGetProperty("contentType", out _));
        var downloadUrl = downloadBody.GetProperty("url").GetString()!;

        using (var plain = new HttpClient())
        {
            using var get = await plain.GetAsync(downloadUrl);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            Assert.Equal(payload, await get.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task TamperedSignatureIsRejected()
    {
        using var upload = await _host.PresignAsync("presign-upload", new { key = Key });
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);

        var body = await ReadJsonAsync(upload);
        var url = body.GetProperty("url").GetString()!;

        using var plain = new HttpClient();
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes("payload"));
        using var put = await plain.PutAsync(url, content);
        Assert.True(put.IsSuccessStatusCode);

        using var download = await _host.PresignAsync("presign-download", new { key = Key });
        var downloadUrl = (await ReadJsonAsync(download)).GetProperty("url").GetString()!;

        var tampered = TamperSignature(downloadUrl);
        using var denied = await plain.GetAsync(tampered);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task ExpiryIsClampedToTheAcceptedRange()
    {
        using var tooShort = await _host.PresignAsync(
            "presign-upload",
            new { key = Key, expiresSeconds = 5 });
        Assert.Equal(60, (await ReadJsonAsync(tooShort)).GetProperty("expiresSeconds").GetInt32());

        using var tooLong = await _host.PresignAsync(
            "presign-upload",
            new { key = Key, expiresSeconds = 9_999_999 });
        Assert.Equal(
            604800,
            (await ReadJsonAsync(tooLong)).GetProperty("expiresSeconds").GetInt32());
    }

    [Fact]
    public async Task UnknownBucketAndMissingDownloadObjectAre404()
    {
        using var noBucket = await _host.PresignAsync(
            "presign-upload",
            new { key = Key },
            bucket: "no-such-bucket");
        Assert.Equal(HttpStatusCode.NotFound, noBucket.StatusCode);
        Assert.Equal("no_such_bucket", await ReadCodeAsync(noBucket));

        using var noKey = await _host.PresignAsync(
            "presign-download",
            new { key = "missing.txt" });
        Assert.Equal(HttpStatusCode.NotFound, noKey.StatusCode);
        Assert.Equal("no_such_key", await ReadCodeAsync(noKey));
    }

    [Fact]
    public async Task NoRootKeyIsAConflict()
    {
        await using var bare = await RunningHost.StartAsync(
            Path.Combine(_directory, "no-root"),
            seedRootKey: false);
        await bare.LoginAsync();
        await bare.CreateBucketAsync(Bucket);

        using var response = await bare.PresignAsync("presign-upload", new { key = Key });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("no_signing_key", await ReadCodeAsync(response));
    }

    [Fact]
    public async Task ConfiguredPublicOriginWinsOverTheRequestHost()
    {
        await using var proxied = await RunningHost.StartAsync(
            Path.Combine(_directory, "proxied"),
            publicOrigin: "https://cdn.example.test:8443");
        await proxied.LoginAsync();
        await proxied.CreateBucketAsync(Bucket);

        using var response = await proxied.PresignAsync("presign-upload", new { key = Key });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var url = (await ReadJsonAsync(response)).GetProperty("url").GetString()!;
        Assert.StartsWith("https://cdn.example.test:8443/" + Bucket + "/", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadOnlyRoleCannotPresign()
    {
        await using var weak = await RunningHost.StartAsync(
            Path.Combine(_directory, "read-only"),
            role: ConsoleRole.ReadOnly);
        await weak.LoginAsync();

        using var response = await weak.PresignAsync("presign-upload", new { key = Key });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task MultipartUploadAssemblesPartsIntoOneObject()
    {
        const string multipartKey = "multipart/assembled.bin";
        var first = Encoding.UTF8.GetBytes(new string('a', 4096));
        var second = Encoding.UTF8.GetBytes(new string('b', 2048));

        using var create = await _host.CreateMultipartAsync(multipartKey);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var uploadId = (await ReadJsonAsync(create)).GetProperty("uploadId").GetString()!;
        Assert.NotEmpty(uploadId);

        var etags = new List<string>();
        using (var plain = new HttpClient())
        {
            for (var index = 0; index < 2; index++)
            {
                using var presign = await _host.PresignPartAsync(uploadId, index + 1);
                Assert.Equal(HttpStatusCode.OK, presign.StatusCode);

                var url = (await ReadJsonAsync(presign)).GetProperty("url").GetString()!;
                Assert.Contains("partNumber=" + (index + 1), url, StringComparison.Ordinal);
                Assert.Contains("uploadId=" + uploadId, url, StringComparison.Ordinal);

                using var put = await plain.PutAsync(
                    url,
                    new ByteArrayContent(index == 0 ? first : second));
                Assert.True(
                    put.IsSuccessStatusCode,
                    $"PUT part {index + 1} failed with {(int)put.StatusCode}: " +
                    await put.Content.ReadAsStringAsync());

                Assert.NotNull(put.Headers.ETag);
                etags.Add(put.Headers.ETag!.Tag);
            }
        }

        using var complete = await _host.CompleteMultipartAsync(uploadId, new
        {
            parts = new[]
            {
                new { partNumber = 1, etag = etags[0] },
                new { partNumber = 2, etag = etags[1] },
            },
        });
        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);

        var summary = await ReadJsonAsync(complete);
        Assert.Equal(multipartKey, summary.GetProperty("key").GetString());
        Assert.Equal(first.Length + second.Length, summary.GetProperty("size").GetInt64());
        Assert.EndsWith("-2", summary.GetProperty("etag").GetString()!, StringComparison.Ordinal);

        using var download = await _host.PresignAsync("presign-download", new { key = multipartKey });
        var downloadUrl = (await ReadJsonAsync(download)).GetProperty("url").GetString()!;

        using var plainDownload = new HttpClient();
        using var get = await plainDownload.GetAsync(downloadUrl);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(
            first.Concat(second).ToArray(),
            await get.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task UnknownMultipartBucketOrUploadIs404()
    {
        using var noBucket = await _host.CreateMultipartAsync(Key, bucket: "no-such-bucket");
        Assert.Equal(HttpStatusCode.NotFound, noBucket.StatusCode);
        Assert.Equal("no_such_bucket", await ReadCodeAsync(noBucket));

        using var noUpload = await _host.PresignPartAsync("missing-upload", 1);
        Assert.Equal(HttpStatusCode.NotFound, noUpload.StatusCode);
        Assert.Equal("no_such_upload", await ReadCodeAsync(noUpload));

        using var noComplete = await _host.CompleteMultipartAsync(
            "missing-upload",
            new { parts = new[] { new { partNumber = 1, etag = "deadbeef" } } });
        Assert.Equal(HttpStatusCode.NotFound, noComplete.StatusCode);
        Assert.Equal("no_such_upload", await ReadCodeAsync(noComplete));
    }

    [Fact]
    public async Task AbortRemovesTheUpload()
    {
        using var create = await _host.CreateMultipartAsync(Key);
        var uploadId = (await ReadJsonAsync(create)).GetProperty("uploadId").GetString()!;

        using var abort = await _host.AbortMultipartAsync(uploadId);
        Assert.Equal(HttpStatusCode.NoContent, abort.StatusCode);

        using var presign = await _host.PresignPartAsync(uploadId, 1);
        Assert.Equal(HttpStatusCode.NotFound, presign.StatusCode);
        Assert.Equal("no_such_upload", await ReadCodeAsync(presign));
    }

    [Fact]
    public async Task CompletingWithAWrongETagIsABadRequest()
    {
        using var create = await _host.CreateMultipartAsync(Key);
        var uploadId = (await ReadJsonAsync(create)).GetProperty("uploadId").GetString()!;

        using (var plain = new HttpClient())
        {
            using var presign = await _host.PresignPartAsync(uploadId, 1);
            var url = (await ReadJsonAsync(presign)).GetProperty("url").GetString()!;
            using var put = await plain.PutAsync(url, new ByteArrayContent(Encoding.UTF8.GetBytes("part")));
            Assert.True(put.IsSuccessStatusCode);
        }

        using var complete = await _host.CompleteMultipartAsync(
            uploadId,
            new { parts = new[] { new { partNumber = 1, etag = "00000000000000000000000000000000" } } });
        Assert.Equal(HttpStatusCode.BadRequest, complete.StatusCode);
        Assert.Equal("bad_request", await ReadCodeAsync(complete));
    }

    [Fact]
    public async Task ReadOnlyRoleCannotStartMultipart()
    {
        await using var weak = await RunningHost.StartAsync(
            Path.Combine(_directory, "read-only-multipart"),
            role: ConsoleRole.ReadOnly);
        await weak.LoginAsync();

        using var response = await weak.CreateMultipartAsync(Key);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static string TamperSignature(string url)
    {
        const string marker = "X-Amz-Signature=";
        var index = url.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, "The presigned URL carries no signature parameter.");

        var signatureStart = index + marker.Length;
        var replacement = url[signatureStart] == '0' ? '1' : '0';
        return url[..signatureStart] + replacement + url[(signatureStart + 1)..];
    }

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
            ConsoleRole role = ConsoleRole.Admin,
            bool seedRootKey = true,
            string? publicOrigin = null)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            builder.Services.AddS3Sharp(options =>
            {
                options.ConsoleLoginFailureDelay = TimeSpan.Zero;
                options.ConsolePublicOrigin = publicOrigin;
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

        public async Task LoginAsync()
        {
            var content = new StringContent(
                JsonSerializer.Serialize(new { userName = Admin, password = Password }),
                Encoding.UTF8,
                "application/json");
            using var login = await _http.PostAsync("api/console/auth/login", content);

            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        public async Task CreateBucketAsync(string bucket)
        {
            using var response = await SendJsonAsync("api/console/buckets", new { name = bucket });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        }

        public Task<HttpResponseMessage> PresignAsync(
            string route,
            object payload,
            string bucket = Bucket) =>
            SendJsonAsync($"api/console/buckets/{bucket}/objects/{route}", payload);

        public Task<HttpResponseMessage> CreateMultipartAsync(string key, string bucket = Bucket) =>
            SendJsonAsync($"api/console/buckets/{bucket}/multipart", new { key });

        public Task<HttpResponseMessage> PresignPartAsync(
            string uploadId,
            int partNumber,
            string bucket = Bucket) =>
            SendJsonAsync(
                $"api/console/buckets/{bucket}/multipart/{uploadId}/parts/{partNumber}/presign",
                new { });

        public Task<HttpResponseMessage> CompleteMultipartAsync(
            string uploadId,
            object payload,
            string bucket = Bucket) =>
            SendJsonAsync(
                $"api/console/buckets/{bucket}/multipart/{uploadId}/complete",
                payload);

        public Task<HttpResponseMessage> AbortMultipartAsync(string uploadId, string bucket = Bucket)
        {
            var request = new HttpRequestMessage(
                HttpMethod.Delete,
                $"api/console/buckets/{bucket}/multipart/{uploadId}");
            request.Headers.Add(
                ConsoleAuthenticationDefaults.CsrfHeaderName,
                ReadCookie(ConsoleAuthenticationDefaults.CsrfCookieName));

            return _http.SendAsync(request);
        }

        public Task<HttpResponseMessage> SendJsonAsync(string path, object payload)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path)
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
