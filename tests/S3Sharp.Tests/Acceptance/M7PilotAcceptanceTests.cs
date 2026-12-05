using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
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
/// M7b: the run a DJI Pilot / aircraft client would make, kept in CI. A root
/// static key assumes a role with a session policy, the temporary credentials
/// create nothing themselves but push a small object and a multipart object
/// below <c>pilot/</c>, read both back byte for byte, are refused outside their
/// prefix, and stop working once the session is expired.
///
/// <para>
/// <c>scripts/e2e/pilot-sts.mjs</c> is the same sequence with a hand-written
/// SigV4 signer and no SDK at all, which is what proves the server is not just
/// interoperating with the AWS SDK. This file is the automated half: it runs in
/// <c>dotnet test</c>, so a regression is caught without anyone remembering to
/// launch the script.
/// </para>
/// </summary>
public sealed class M7PilotAcceptanceTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Bucket = "pilot-bucket";
    private const string SmallKey = "pilot/small.bin";
    private const string LargeKey = "pilot/large.bin";
    private const string DeniedKey = "outside/report.bin";
    private const int PartSize = 5 * 1024 * 1024;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m7-pilot-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;

    private MetadataDatabase _database = null!;
    private MetadataStore _store = null!;
    private XlObjectStore _objects = null!;
    private WebApplication _app = null!;
    private string _baseUrl = null!;

    public M7PilotAcceptanceTests(ITestOutputHelper output)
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
                "m7-pilot",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ExpiresAtMs: null));

        _objects = new XlObjectStore(_directory, _store);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_store);
        builder.Services.AddSingleton(_objects);
        builder.Services.AddS3Sharp(options =>
        {
            // The sweep would race the expiry step; nothing else is registered.
            
            options.StsSessionCleanupInterval = TimeSpan.FromHours(1);
        });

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

        _baseUrl = addresses!.First().TrimEnd('/');
    }

    public async Task DisposeAsync()
    {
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

    /// <summary>
    /// The whole pilot sequence, in the order the script runs it. One fact
    /// rather than seven keeps the session and bucket lifecycle in one place;
    /// every step reports what it checked so a failure names the phase.
    /// </summary>
    [Fact]
    public async Task PilotShapedRun_AssumeRoleThenDirectUploadThenPolicyAndExpiry()
    {
        // ① Root static credentials trade themselves for a scoped session.
        var session = await AssumeRoleAsync(PilotPolicy(), "pilot-e2e");
        Assert.StartsWith("ASIA", session.AccessKeyId, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(session.SecretAccessKey), "The session has no secret key.");
        Assert.False(string.IsNullOrWhiteSpace(session.SessionToken), "The session has no token.");
        _output.WriteLine($"① session {session.AccessKeyId}");

        // ② The bucket is provisioned by the root key: the session policy only
        // covers pilot/*, so creating a bucket would be denied on purpose.
        using (var root = CreateS3Client())
        {
            await CallAsync(
                () => root.PutBucketAsync(new PutBucketRequest { BucketName = Bucket }),
                "CreateBucket as root");
        }

        using var s3 = CreateS3Client(session);

        // ③ A small object straight from the temporary credentials.
        var small = CreatePayload(512 * 1024, 41);
        using (var body = new MemoryStream(small, writable: false))
        {
            var put = await CallAsync(
                () => s3.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = SmallKey,
                        InputStream = body,
                        ContentType = "application/octet-stream",
                    }),
                "PutObject with the session");
            Assert.False(string.IsNullOrWhiteSpace(put.ETag), "PutObject returned no ETag.");
            _output.WriteLine($"③ PUT {SmallKey} ETag {put.ETag}");
        }

        // ④ A multipart object, which is how an aircraft ships large logs.
        var partOne = CreatePayload(PartSize, 42);
        var partTwo = CreatePayload(768 * 1024, 43);
        var initiate = await CallAsync(
            () => s3.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = LargeKey,
                    ContentType = "application/octet-stream",
                }),
            "CreateMultipartUpload with the session");
        Assert.False(string.IsNullOrWhiteSpace(initiate.UploadId), "CreateMultipartUpload returned no upload id.");

        var first = await UploadPartAsync(s3, LargeKey, initiate.UploadId, 1, partOne);
        var second = await UploadPartAsync(s3, LargeKey, initiate.UploadId, 2, partTwo);

        var complete = await CallAsync(
            () => s3.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = LargeKey,
                    UploadId = initiate.UploadId,
                    PartETags = new List<PartETag> { first, second },
                }),
            "CompleteMultipartUpload with the session");
        Assert.Matches("^\"[0-9a-f]{32}-2\"$", complete.ETag);
        _output.WriteLine($"④ multipart ETag {complete.ETag}");

        // ⑤ HEAD and GET agree with what was written.
        var head = await CallAsync(
            () => s3.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = Bucket, Key = LargeKey }),
            "HeadObject with the session");
        Assert.Equal(partOne.Length + partTwo.Length, head.ContentLength);

        using (var get = await CallAsync(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = LargeKey }),
            "GetObject with the session"))
        using (var buffer = new MemoryStream())
        {
            await get.ResponseStream.CopyToAsync(buffer);
            var body = buffer.ToArray();
            Assert.Equal(partOne.Length + partTwo.Length, body.Length);
            Assert.True(
                body.AsSpan(0, partOne.Length).SequenceEqual(partOne),
                "The first uploaded part was not read back verbatim.");
            Assert.True(
                body.AsSpan(partOne.Length).SequenceEqual(partTwo),
                "The second uploaded part was not read back verbatim.");
        }

        using (var get = await CallAsync(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = SmallKey }),
            "GetObject of the small object"))
        using (var buffer = new MemoryStream())
        {
            await get.ResponseStream.CopyToAsync(buffer);
            Assert.True(buffer.ToArray().AsSpan().SequenceEqual(small), "The small object changed on the way back.");
        }

        _output.WriteLine($"⑤ read back {partOne.Length + partTwo.Length} bytes");

        // ⑥ The same credentials are refused outside their policy.
        var denied = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => s3.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = Bucket,
                    Key = DeniedKey,
                    ContentBody = "denied",
                }));

        Assert.True(
            denied.StatusCode == HttpStatusCode.Forbidden && denied.ErrorCode == "AccessDenied",
            $"Expected 403 AccessDenied, got {(int)denied.StatusCode} {denied.ErrorCode} "
            + $"(request id {denied.RequestId}): {denied.Message}");
        _output.WriteLine($"⑥ {DeniedKey} -> 403 {denied.ErrorCode}");

        // ⑦ Expiry is simulated by moving the stored expiry into the past; the
        // minimum session the parser accepts is 900 s, too long to wait out.
        var stored = await _store.FindStsSessionAsync(session.SessionToken);
        Assert.NotNull(stored);
        Assert.True(
            await _store.DeleteStsSessionAsync(session.SessionToken),
            "The session issued by AssumeRole should exist in the metadata store.");
        await _store.CreateStsSessionAsync(
            stored! with { ExpiresAtMs = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds() });

        var expired = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = SmallKey }));
        Assert.True(
            expired.StatusCode == HttpStatusCode.Forbidden && expired.ErrorCode == "ExpiredToken",
            $"Expected 403 ExpiredToken, got {(int)expired.StatusCode} {expired.ErrorCode} "
            + $"(request id {expired.RequestId}): {expired.Message}");
        _output.WriteLine($"⑦ expired session -> 403 {expired.ErrorCode}");
    }

    private AmazonS3Config CreateS3Config()
    {
        var config = new AmazonS3Config
        {
            ServiceURL = _baseUrl,
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
            Timeout = TimeSpan.FromMinutes(5),
        };

        // A plain S3 client sends no CRC32 trailers; the checksum suite covers
        // the SDK default separately.
        config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
        config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        return config;
    }

    private AmazonS3Client CreateS3Client()
        => new(new BasicAWSCredentials(RootAccessKeyId, RootSecretKey), CreateS3Config());

    private AmazonS3Client CreateS3Client(Credentials credentials)
        => new(
            new SessionAWSCredentials(
                credentials.AccessKeyId,
                credentials.SecretAccessKey,
                credentials.SessionToken),
            CreateS3Config());

    private async Task<Credentials> AssumeRoleAsync(string policy, string sessionName)
    {
        var config = new AmazonSecurityTokenServiceConfig
        {
            ServiceURL = _baseUrl,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
            Timeout = TimeSpan.FromMinutes(2),
        };

        using var sts = new AmazonSecurityTokenServiceClient(
            new BasicAWSCredentials(RootAccessKeyId, RootSecretKey),
            config);

        var response = await CallAsync(
            () => sts.AssumeRoleAsync(
                new AssumeRoleRequest
                {
                    RoleArn = "arn:aws:iam::000000000000:role/pilot-e2e",
                    RoleSessionName = sessionName,
                    DurationSeconds = 3600,
                    Policy = policy,
                }),
            "sts:AssumeRole");

        return response.Credentials;
    }

    private async Task<PartETag> UploadPartAsync(
        AmazonS3Client s3,
        string key,
        string uploadId,
        int partNumber,
        byte[] payload)
    {
        using var stream = new MemoryStream(payload, writable: false);
        var response = await CallAsync(
            () => s3.UploadPartAsync(
                new UploadPartRequest
                {
                    BucketName = Bucket,
                    Key = key,
                    UploadId = uploadId,
                    PartNumber = partNumber,
                    InputStream = stream,
                    PartSize = payload.Length,
                }),
            $"UploadPart {partNumber}");

        return new PartETag(partNumber, response.ETag);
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
                $"{operation} failed: {exception.ErrorCode} ({(int)exception.StatusCode} {exception.StatusCode}), "
                + $"request id {exception.RequestId}: {exception.Message}",
                exception);
        }
    }

    private static byte[] CreatePayload(int length, byte seed)
    {
        var payload = new byte[length];
        for (var index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)(seed + (index * 7));
        }

        return payload;
    }

    private static string PilotPolicy()
        => $$"""
            {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":["s3:PutObject","s3:GetObject"],"Resource":"arn:aws:s3:::{{Bucket}}/pilot/*"}]}
            """;
}
