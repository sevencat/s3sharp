using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// The M5c bootstrap run: a host wired only through <c>AddS3SharpStorage</c>
/// serves the data plane, and everything it wrote is still readable after the
/// process is torn down and a second host opens the same directory.
/// </summary>
public sealed class HostStorageTests
{
    private const string Region = "us-east-1";
    private const string AccessKeyId = "AKIAHOSTSTORAGEEXMPL";
    private const string SecretKey = "host-storage-test-secret-key-0123456789";
    private const string Bucket = "host-storage-bucket";
    private const string PersistedKey = "persisted.txt";
    private const string ScratchKey = "scratch.txt";
    private const string Payload = "survives a restart";

    [Fact]
    public async Task ObjectsSurviveAHostRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "s3sharp-m5c-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = await StartAsync(directory);
            try
            {
                using var s3 = CreateClient(first.BaseUrl);
                await s3.PutBucketAsync(new PutBucketRequest { BucketName = Bucket });
                await s3.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = PersistedKey,
                        ContentBody = Payload,
                    });
                await s3.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = ScratchKey,
                        ContentBody = "throwaway",
                    });

                using var get = await s3.GetObjectAsync(
                    new GetObjectRequest { BucketName = Bucket, Key = PersistedKey });
                using var reader = new StreamReader(get.ResponseStream);
                Assert.Equal(Payload, await reader.ReadToEndAsync());

                await s3.DeleteObjectAsync(
                    new DeleteObjectRequest { BucketName = Bucket, Key = ScratchKey });
            }
            finally
            {
                await first.DisposeAsync();
            }

            var second = await StartAsync(directory);
            try
            {
                using var s3 = CreateClient(second.BaseUrl);
                using var get = await s3.GetObjectAsync(
                    new GetObjectRequest { BucketName = Bucket, Key = PersistedKey });
                using var reader = new StreamReader(get.ResponseStream);
                Assert.Equal(Payload, await reader.ReadToEndAsync());

                var deleted = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
                    () => s3.GetObjectAsync(
                        new GetObjectRequest { BucketName = Bucket, Key = ScratchKey }));
                Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
            }
            finally
            {
                await second.DisposeAsync();
            }
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// The host writes into the data directory itself: <c>objects/</c>, <c>xl.format.json</c> and
    /// <c>metadata.db</c> sit beside each other, and no per-disk subdirectory is created.
    /// </summary>
    [Fact]
    public async Task StorageKeepsEverythingUnderOneDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "s3sharp-m5c-" + Guid.NewGuid().ToString("N"));
        try
        {
            var host = await StartAsync(directory);
            try
            {
                using var s3 = CreateClient(host.BaseUrl);
                await s3.PutBucketAsync(new PutBucketRequest { BucketName = Bucket });
                await s3.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = PersistedKey,
                        ContentBody = Payload,
                    });
            }
            finally
            {
                await host.DisposeAsync();
            }

            Assert.True(Directory.Exists(Path.Combine(directory, "objects")));
            Assert.True(File.Exists(Path.Combine(directory, "xl.format.json")));
            Assert.True(File.Exists(Path.Combine(directory, "metadata.db")));
            Assert.Empty(Directory.GetDirectories(directory, "disk-*"));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static async Task<RunningHost> StartAsync(string directory)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddS3Sharp();
        builder.Services.AddS3SharpStorage(
            new S3SharpStorageOptions
            {
                DataDirectory = directory,
                BootstrapAccessKeyId = AccessKeyId,
                BootstrapSecretAccessKey = SecretKey,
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

        return new RunningHost(app, addresses!.First().TrimEnd('/'));
    }

    private static AmazonS3Client CreateClient(string baseUrl) => new(
        AccessKeyId,
        SecretKey,
        new AmazonS3Config
        {
            ServiceURL = baseUrl,
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
        });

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

        public RunningHost(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public string BaseUrl { get; }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
