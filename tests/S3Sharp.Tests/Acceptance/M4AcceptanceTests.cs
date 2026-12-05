using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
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
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Protocol.S3.Sts;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Acceptance;

/// <summary>
/// The M4 end-to-end acceptance run: a real Kestrel port serving the same
/// dispatcher the host installs, driven by the official AWS SDKs. It proves the
/// STS branch and the data plane close the loop — a root static key trades itself
/// for temporary credentials, those credentials create a bucket, upload a
/// multipart object, read it back, obey their session policy, and stop working
/// once the session expires. One 3 GiB case stays gated behind
/// <c>S3SHARP_M4_LARGE=1</c> so the normal suite never writes gigabytes.
/// </summary>
public sealed class M4AcceptanceTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string FormContentType = "application/x-www-form-urlencoded";
    private const int PartSize = 5 * 1024 * 1024;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m4-" + Guid.NewGuid().ToString("N"));

    private MetadataDatabase _database = null!;
    private MetadataStore _store = null!;
    private XlObjectStore _objects = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string _baseUrl = null!;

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
                "m4-acceptance",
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
            // Both loops would only add noise: no heal service is registered and
            // the sweep would race the expiry test.
            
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
        _http = new HttpClient { BaseAddress = new Uri(_baseUrl + "/") };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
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
    /// ① and ②: the SecurityToken SDK assumes a role over <c>POST /</c> (the
    /// aws-cli shape), and the temporary credentials then create a bucket and
    /// upload three parts of an object concurrently, which reads back verbatim.
    /// </summary>
    [Fact]
    public async Task AssumeRoleThroughTheSdk_ThenMultipartUploadAndRead()
    {
        const string bucket = "m4-sdk-bucket";
        const string key = "ingest/flight-log.bin";

        var credentials = await AssumeRoleAsync(AllowEverythingIn(bucket), "m4-sdk");
        Assert.StartsWith("ASIA", credentials.AccessKeyId, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(credentials.SecretAccessKey));
        Assert.False(string.IsNullOrWhiteSpace(credentials.SessionToken));

        using var s3 = CreateS3Client(credentials);
        await CallAsync(
            () => s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket }),
            "CreateBucket");

        var initiate = await CallAsync(
            () => s3.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest
                {
                    BucketName = bucket,
                    Key = key,
                    ContentType = "application/octet-stream",
                }),
            "CreateMultipartUpload");

        Assert.False(string.IsNullOrWhiteSpace(initiate.UploadId));

        var first = CreatePayload(PartSize, 0x11);
        var second = CreatePayload(PartSize, 0x22);
        var tail = CreatePayload(512 * 1024, 0x33);

        var parts = await Task.WhenAll(
            UploadPartAsync(s3, bucket, key, initiate.UploadId, 1, first),
            UploadPartAsync(s3, bucket, key, initiate.UploadId, 2, second),
            UploadPartAsync(s3, bucket, key, initiate.UploadId, 3, tail));

        var complete = await CallAsync(
            () => s3.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest
                {
                    BucketName = bucket,
                    Key = key,
                    UploadId = initiate.UploadId,
                    PartETags = parts.OrderBy(part => part.PartNumber).ToList(),
                }),
            "CompleteMultipartUpload");

        Assert.Matches("^\"[0-9a-f]{32}-3\"$", complete.ETag);

        using var response = await CallAsync(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }),
            "GetObject");

        Assert.Equal("application/octet-stream", response.Headers.ContentType);
        Assert.Equal(first.Length + second.Length + tail.Length, response.ContentLength);

        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer);
        var body = buffer.ToArray();

        Assert.Equal(first.Length + second.Length + tail.Length, body.Length);
        Assert.True(
            body.AsSpan(0, first.Length).SequenceEqual(first),
            "The first uploaded part was not read back verbatim.");
        Assert.True(
            body.AsSpan(first.Length, second.Length).SequenceEqual(second),
            "The second uploaded part was not read back verbatim.");
        Assert.True(
            body.AsSpan(first.Length + second.Length).SequenceEqual(tail),
            "The final uploaded part was not read back verbatim.");
    }

    /// <summary>
    /// ③: a session policy that permits one key prefix must allow writes and
    /// reads below it and answer 403 <c>AccessDenied</c> everywhere else.
    /// </summary>
    [Fact]
    public async Task SessionPolicy_AllowsThePrefixAndDeniesEverythingElse()
    {
        const string bucket = "m4-policy-bucket";
        const string allowedKey = "allowed/report.json";
        const string deniedKey = "outside/report.json";
        const string payload = "{\"ok\":true}";

        using (var root = CreateS3Client())
        {
            await CallAsync(
                () => root.PutBucketAsync(new PutBucketRequest { BucketName = bucket }),
                "CreateBucket as root");
        }

        var credentials = await AssumeRoleAsync(PrefixPolicy(bucket, "allowed/"), "m4-policy");
        using var s3 = CreateS3Client(credentials);

        await CallAsync(
            () => s3.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = bucket,
                    Key = allowedKey,
                    ContentBody = payload,
                    ContentType = "application/json",
                }),
            "PutObject inside the allowed prefix");

        using var get = await CallAsync(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = allowedKey }),
            "GetObject inside the allowed prefix");
        using (var reader = new StreamReader(get.ResponseStream))
        {
            Assert.Equal(payload, await reader.ReadToEndAsync());
        }

        var denied = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => s3.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = bucket,
                    Key = deniedKey,
                    ContentBody = payload,
                }));

        Assert.True(
            denied.StatusCode == HttpStatusCode.Forbidden && denied.ErrorCode == "AccessDenied",
            $"Expected 403 AccessDenied, got {(int)denied.StatusCode} {denied.ErrorCode} "
            + $"(request id {denied.RequestId}): {denied.Message}");
    }

    /// <summary>
    /// ④: once the stored session expiry is in the past, the same credentials
    /// fail with <c>ExpiredToken</c> before the signature is even checked.
    /// </summary>
    [Fact]
    public async Task ExpiredSessionToken_IsRejectedWithExpiredToken()
    {
        const string bucket = "m4-expiry-bucket";
        const string key = "ping.txt";

        using (var root = CreateS3Client())
        {
            await CallAsync(
                () => root.PutBucketAsync(new PutBucketRequest { BucketName = bucket }),
                "CreateBucket as root");
            await CallAsync(
                () => root.PutObjectAsync(
                    new PutObjectRequest { BucketName = bucket, Key = key, ContentBody = "pong" }),
                "PutObject as root");
        }

        var credentials = await AssumeRoleAsync(AllowEverythingIn(bucket), "m4-expiry");

        var session = await _store.FindStsSessionAsync(credentials.SessionToken);
        Assert.NotNull(session);
        Assert.True(
            await _store.DeleteStsSessionAsync(credentials.SessionToken),
            "The session issued by AssumeRole should exist in the metadata store.");

        await _store.CreateStsSessionAsync(
            session! with { ExpiresAtMs = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds() });

        using var s3 = CreateS3Client(credentials);
        var expired = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }));

        Assert.True(
            expired.StatusCode == HttpStatusCode.Forbidden && expired.ErrorCode == "ExpiredToken",
            $"Expected 403 ExpiredToken, got {(int)expired.StatusCode} {expired.ErrorCode} "
            + $"(request id {expired.RequestId}): {expired.Message}");
    }

    /// <summary>
    /// ⑤: the aws-cli shape — an unsigned-body form POST to <c>/</c> whose
    /// credential scope names the <c>sts</c> service — is routed to STS and the
    /// credentials it returns work on the data plane.
    /// </summary>
    [Fact]
    public async Task AwsCliShapedPostRoot_IssuesCredentialsThatCanWrite()
    {
        const string bucket = "m4-cli-bucket";
        const string key = "from-cli.txt";

        using (var root = CreateS3Client())
        {
            await CallAsync(
                () => root.PutBucketAsync(new PutBucketRequest { BucketName = bucket }),
                "CreateBucket as root");
        }

        using var response = await SendSignedStsFormAsync(
            "Action=GetSessionToken&Version=2011-06-15&DurationSeconds=3600");

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.IsSuccessStatusCode,
            $"STS returned {(int)response.StatusCode}: {body}");

        var document = XDocument.Parse(body);
        var credentials = document.Root!
            .Element(StsXml.Namespace + "GetSessionTokenResult")!
            .Element(StsXml.Namespace + "Credentials")!;

        var accessKeyId = credentials.Element(StsXml.Namespace + "AccessKeyId")!.Value;
        var secret = credentials.Element(StsXml.Namespace + "SecretAccessKey")!.Value;
        var token = credentials.Element(StsXml.Namespace + "SessionToken")!.Value;

        Assert.StartsWith("ASIA", accessKeyId, StringComparison.Ordinal);

        using var s3 = new AmazonS3Client(
            new SessionAWSCredentials(accessKeyId, secret, token),
            CreateS3Config());
        await CallAsync(
            () => s3.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = bucket,
                    Key = key,
                    ContentBody = "from the cli shape",
                }),
            "PutObject with the CLI-shaped session");

        using var rootClient = CreateS3Client();
        using var get = await CallAsync(
            () => rootClient.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }),
            "GetObject as root");
        using var reader = new StreamReader(get.ResponseStream);
        Assert.Equal("from the cli shape", await reader.ReadToEndAsync());
    }

    /// <summary>
    /// ② at full size: 48 × 64 MiB = 3 GiB through the same path. Off unless
    /// <c>S3SHARP_M4_LARGE=1</c> is set, because it writes gigabytes to the
    /// temp disk and takes minutes.
    /// </summary>
    [LargeFact]
    public async Task LargeMultipartUpload_StreamsThreeGigabytes()
    {
        const string bucket = "m4-large-bucket";
        const string key = "large/three-gib.bin";
        const long largePartSize = 64L * 1024 * 1024;
        const int partCount = 48;

        var credentials = await AssumeRoleAsync(AllowEverythingIn(bucket), "m4-large");
        using var s3 = CreateS3Client(credentials);
        await CallAsync(
            () => s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket }),
            "CreateBucket");

        var initiate = await CallAsync(
            () => s3.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest
                {
                    BucketName = bucket,
                    Key = key,
                    ContentType = "application/octet-stream",
                }),
            "CreateMultipartUpload");

        using var gate = new SemaphoreSlim(4);
        var uploads = Enumerable.Range(1, partCount).Select(async partNumber =>
        {
            await gate.WaitAsync();
            try
            {
                using var payload = new PatternStream(largePartSize, seed: partNumber);
                var response = await CallAsync(
                    () => s3.UploadPartAsync(
                        new UploadPartRequest
                        {
                            BucketName = bucket,
                            Key = key,
                            UploadId = initiate.UploadId,
                            PartNumber = partNumber,
                            InputStream = payload,
                            PartSize = largePartSize,
                        }),
                    $"UploadPart {partNumber}");

                return new PartETag(partNumber, response.ETag);
            }
            finally
            {
                gate.Release();
            }
        });

        var parts = await Task.WhenAll(uploads);

        var complete = await CallAsync(
            () => s3.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest
                {
                    BucketName = bucket,
                    Key = key,
                    UploadId = initiate.UploadId,
                    PartETags = parts.ToList(),
                }),
            "CompleteMultipartUpload");

        Assert.EndsWith("-48\"", complete.ETag, StringComparison.Ordinal);

        var metadata = await CallAsync(
            () => s3.GetObjectMetadataAsync(
                new GetObjectMetadataRequest { BucketName = bucket, Key = key }),
            "HeadObject");

        Assert.Equal(largePartSize * partCount, metadata.ContentLength);
    }

    private AmazonS3Config CreateS3Config()
    {
        var config = new AmazonS3Config
        {
            ServiceURL = _baseUrl,
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
            Timeout = TimeSpan.FromMinutes(15),
        };

        // The SDK otherwise attaches CRC32 trailers the server has no reason to
        // demand; the protocol accepts them, but leaving them off keeps this test
        // on the same wire shape a plain S3 client sends.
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
                    RoleArn = "arn:aws:iam::000000000000:role/m4-acceptance",
                    RoleSessionName = sessionName,
                    DurationSeconds = 3600,
                    Policy = policy,
                }),
            "sts:AssumeRole");

        return response.Credentials;
    }

    private async Task<PartETag> UploadPartAsync(
        AmazonS3Client s3,
        string bucket,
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
                    BucketName = bucket,
                    Key = key,
                    UploadId = uploadId,
                    PartNumber = partNumber,
                    InputStream = stream,
                    PartSize = payload.Length,
                }),
            $"UploadPart {partNumber}");

        return new PartETag(partNumber, response.ETag);
    }

    /// <summary>
    /// Signs and sends an STS Query request to <c>/</c> exactly like the aws CLI:
    /// a form body signed with the parent static key and scoped to the
    /// <c>sts</c> service, with no <c>/sts</c> path alias.
    /// </summary>
    private async Task<HttpResponseMessage> SendSignedStsFormAsync(string body)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var payloadHash = SigV4CanonicalRequest.ComputeSha256Hex(payload);
        var now = DateTimeOffset.UtcNow;
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var host = new Uri(_baseUrl).Authority;

        var headers = new List<KeyValuePair<string, string>>
        {
            new("Host", host),
            new("Content-Type", FormContentType),
            new("x-amz-content-sha256", payloadHash),
            new("x-amz-date", amzDate),
        };

        string[] signedHeaderNames = ["content-type", "host", "x-amz-content-sha256", "x-amz-date"];

        var request = new SigV4Request("POST", "/", headers: headers);
        var canonical = SigV4CanonicalRequest.Build(request, signedHeaderNames, payloadHash);
        var scope = new SigV4CredentialScope(RootAccessKeyId, dateStamp, Region, "sts");
        var stringToSign = SigV4SigningKey.BuildStringToSign(amzDate, scope, canonical);
        var signature = SigV4SigningKey.ComputeSignature(
            SigV4SigningKey.Derive(RootSecretKey, dateStamp, Region, "sts"),
            stringToSign);

        var authorization =
            $"AWS4-HMAC-SHA256 Credential={RootAccessKeyId}/{dateStamp}/{Region}/sts/aws4_request, "
            + $"SignedHeaders={string.Join(';', signedHeaderNames)}, Signature={signature}";

        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUrl + "/"))
        {
            Content = new ByteArrayContent(payload),
        };

        message.Content.Headers.ContentType = new MediaTypeHeaderValue(FormContentType);
        message.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        message.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        message.Headers.TryAddWithoutValidation("Authorization", authorization);

        return await _http.SendAsync(message);
    }

    /// <summary>Runs a call and, on failure, reports the code and request id the client saw.</summary>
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

    private static string AllowEverythingIn(string bucket)
        => $$"""
            {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"s3:*","Resource":["arn:aws:s3:::{{bucket}}","arn:aws:s3:::{{bucket}}/*"]}]}
            """;

    private static string PrefixPolicy(string bucket, string prefix)
        => $$"""
            {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":["s3:PutObject","s3:GetObject"],"Resource":"arn:aws:s3:::{{bucket}}/{{prefix}}*"}]}
            """;

    /// <summary>A seekable, allocation-free source of deterministic bytes for the large upload.</summary>
    private sealed class PatternStream : Stream
    {
        private readonly long _length;
        private readonly byte _seed;
        private long _position;

        public PatternStream(long length, int seed)
        {
            _length = length;
            _seed = (byte)seed;
        }

        public override bool CanRead => true;

        public override bool CanSeek => true;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = _length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var take = (int)Math.Min(buffer.Length, remaining);
            for (var index = 0; index < take; index++)
            {
                buffer[index] = (byte)(_seed + _position + index);
            }

            _position += take;
            return take;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };

            if (target < 0)
            {
                throw new IOException("Cannot seek before the start of the stream.");
            }

            _position = target;
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();
    }
}

/// <summary>A fact that only runs when <c>S3SHARP_M4_LARGE=1</c> is set.</summary>
public sealed class LargeFactAttribute : FactAttribute
{
    public LargeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("S3SHARP_M4_LARGE") != "1")
        {
            Skip = "Set S3SHARP_M4_LARGE=1 to run the 3 GiB multipart acceptance upload.";
        }
    }
}
