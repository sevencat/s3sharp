using System.Collections.Concurrent;
using System.Diagnostics;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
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
using Xunit.Abstractions;

namespace S3Sharp.Tests.Acceptance;

/// <summary>
/// M7e: 100 simultaneous PutObject calls against one erasure-coded store. The assertion is not
/// throughput but correctness under contention: every call must answer 2xx, every ETag must be
/// distinct, the listing must hold exactly the 100 keys, and sampled reads must match the bytes
/// that were sent. A single 5xx fails the test because the client retries are disabled.
/// </summary>
public sealed class M7ConcurrencyAcceptanceTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const int Writers = 100;
    private const int PayloadSize = 1024 * 1024;
    private const string Bucket = "m7-concurrency";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m7-concurrency-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;

    private MetadataDatabase _database = null!;
    private MetadataStore _store = null!;
    private WebApplication _app = null!;
    private AmazonS3Client _s3 = null!;

    public M7ConcurrencyAcceptanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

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
                "m7-concurrency",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ExpiresAtMs: null));

        var objects = new XlObjectStore(_directory, _store);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_store);
        builder.Services.AddSingleton(objects);
        builder.Services.AddS3Sharp(options =>
        {
            
            options.StsSessionCleanupInterval = TimeSpan.FromHours(1);
        });

        _app = builder.Build();
        _app.UseS3Sharp();
        await _app.StartAsync();

        var address = _app.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses
            .First()
            .TrimEnd('/');

        var config = new AmazonS3Config
        {
            ServiceURL = address,
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
            Timeout = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = Writers * 2,
        };

        _s3 = new AmazonS3Client(new BasicAWSCredentials(RootAccessKeyId, RootSecretKey), config);
        await _s3.PutBucketAsync(new PutBucketRequest { BucketName = Bucket });
    }

    public async Task DisposeAsync()
    {
        _s3.Dispose();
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
    public async Task HundredConcurrentPuts_AllSucceedWithoutServerErrors()
    {
        var etags = new ConcurrentBag<string>();
        var failures = new ConcurrentBag<string>();
        var watch = Stopwatch.StartNew();

        var writers = Enumerable.Range(0, Writers).Select(async index =>
        {
            var key = "stress/object-" + index.ToString("D3") + ".bin";
            var payload = CreatePayload(index);

            try
            {
                using var stream = new MemoryStream(payload, writable: false);
                var response = await _s3.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = key,
                        InputStream = stream,
                        ContentType = "application/octet-stream",
                    });

                etags.Add(response.ETag);
            }
            catch (AmazonS3Exception exception)
            {
                failures.Add($"{key}: {(int)exception.StatusCode} {exception.ErrorCode}: {exception.Message}");
            }
        });

        await Task.WhenAll(writers);
        watch.Stop();

        var rate = Writers / watch.Elapsed.TotalSeconds;
        _output.WriteLine(
            $"{Writers} concurrent PUT of {PayloadSize / 1024} KiB finished in "
            + $"{watch.Elapsed.TotalSeconds:F2}s ({rate:F0} PUT/s)");

        Assert.Empty(failures);
        Assert.Equal(Writers, etags.Count);
        Assert.Equal(Writers, etags.Distinct(StringComparer.Ordinal).Count());

        var listing = await _s3.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = Bucket, Prefix = "stress/" });

        Assert.Equal(Writers, listing.KeyCount);
        Assert.Equal(
            Writers,
            listing.S3Objects.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count());

        foreach (var index in new[] { 0, 42, 99 })
        {
            var key = "stress/object-" + index.ToString("D3") + ".bin";
            using var response = await _s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = key });
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer);

            Assert.True(
                buffer.ToArray().AsSpan().SequenceEqual(CreatePayload(index)),
                $"Object {key} did not read back verbatim.");
        }
    }

    /// <summary>Deterministic, seed-per-key bytes so a mixed-up object is detectable.</summary>
    private static byte[] CreatePayload(int seed)
    {
        var payload = new byte[PayloadSize];
        var state = (uint)(seed * 2654435761u) | 1u;
        for (var index = 0; index < payload.Length; index++)
        {
            state = (state * 1664525u) + 1013904223u;
            payload[index] = (byte)(state >> 24);
        }

        return payload;
    }
}
