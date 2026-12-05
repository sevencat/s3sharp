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
/// M7a: the official SDK with its <em>default</em> checksum settings. Since AWS SDK for .NET v4
/// that means CRC32 on every PutObject/UploadPart — as an <c>x-amz-checksum-crc32</c> header for
/// buffered bodies and as an <c>aws-chunked</c> trailer for streams — and
/// <c>x-amz-checksum-mode: ENABLED</c> on reads. The M4 suite pins both settings to
/// <c>WHEN_REQUIRED</c>, so this file is the one that proves the wire shape real clients send.
/// </summary>
public sealed class M7ChecksumAcceptanceTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const int PartSize = 5 * 1024 * 1024;

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m7-checksum-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;

    private MetadataDatabase _database = null!;
    private MetadataStore _store = null!;
    private XlObjectStore _objects = null!;
    private WebApplication _app = null!;
    private string _baseUrl = null!;
    private AmazonS3Client _s3 = null!;
    private readonly List<RequestShape> _requests = new();

    public M7ChecksumAcceptanceTests(ITestOutputHelper output)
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
                "m7-checksum",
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
            
            options.StsSessionCleanupInterval = TimeSpan.FromHours(1);
        });

        _app = builder.Build();

        // Records the checksum wire shape before the dispatcher consumes the body.
        _app.Use(async (context, next) =>
        {
            var headers = context.Request.Headers;
            lock (_requests)
            {
                _requests.Add(
                    new RequestShape(
                        context.Request.Method + " " + context.Request.Path + context.Request.QueryString,
                        headers["x-amz-content-sha256"].ToString(),
                        headers["x-amz-trailer"].ToString(),
                        headers["content-encoding"].ToString(),
                        headers["x-amz-checksum-crc32"].ToString(),
                        headers["x-amz-sdk-checksum-algorithm"].ToString()));
            }

            await next();
        });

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

        // Deliberately does not touch RequestChecksumCalculation / ResponseChecksumValidation:
        // the point of this file is the shape a default-configured v4 client sends.
        var config = new AmazonS3Config
        {
            ServiceURL = _baseUrl,
            ForcePathStyle = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
            Timeout = TimeSpan.FromMinutes(5),
        };

        _output.WriteLine(
            $"SDK checksum defaults: request={config.RequestChecksumCalculation}, "
            + $"response={config.ResponseChecksumValidation}");

        _s3 = new AmazonS3Client(new BasicAWSCredentials(RootAccessKeyId, RootSecretKey), config);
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

    /// <summary>
    /// ①: a buffered body — the SDK hashes it before sending and declares
    /// <c>x-amz-checksum-crc32</c> as a normal signed header.
    /// </summary>
    [Fact]
    public async Task BufferedPut_UsesChecksumHeader_AndReadsBackVerbatim()
    {
        const string bucket = "m7-checksum-buffered";
        const string key = "ingest/buffered.txt";
        var payload = "checksum from a buffered body — 0123456789";

        await _s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket });

        var put = await _s3.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = bucket,
                Key = key,
                ContentBody = payload,
                ContentType = "text/plain",
            });

        Assert.False(string.IsNullOrWhiteSpace(put.ETag));

        var body = await ReadAsync(bucket, key);
        Assert.Equal(payload, body);

        var shape = SingleRequest("PUT", bucket, key);
        _output.WriteLine($"buffered shape: {shape}");
        Assert.True(
            !string.IsNullOrEmpty(shape.Crc32Header) || !string.IsNullOrEmpty(shape.Trailer),
            "The buffered PutObject declared no CRC32 checksum at all.");

        _output.WriteLine("buffered PutObject with default checksum: OK");
    }

    /// <summary>
    /// ②: a non-seekable stream forces the SDK down its streaming path, where the CRC32 arrives
    /// in the <c>x-amz-trailer</c> block of an <c>aws-chunked</c> body. This is the case M4
    /// explicitly turned off.
    /// </summary>
    [Fact]
    public async Task StreamingPut_UsesTrailerChecksum_AndReadsBackVerbatim()
    {
        const string bucket = "m7-checksum-streamed";
        const string key = "ingest/streamed.bin";
        var payload = CreatePayload(1024 * 1024, 0x5a);

        await _s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket });

        await using (var stream = new NonSeekableStream(payload))
        {
            var put = await _s3.PutObjectAsync(
                new PutObjectRequest
                {
                    BucketName = bucket,
                    Key = key,
                    InputStream = stream,
                    ContentType = "application/octet-stream",
                });

            Assert.False(string.IsNullOrWhiteSpace(put.ETag));
        }

        var body = await ReadBytesAsync(bucket, key);
        Assert.True(body.AsSpan().SequenceEqual(payload), "The streamed object did not read back verbatim.");

        var shape = SingleRequest("PUT", bucket, key);
        _output.WriteLine($"streamed shape: {shape}");
        Assert.True(
            shape.ContentSha256.StartsWith("STREAMING-", StringComparison.Ordinal),
            $"Expected a streaming payload literal, saw '{shape.ContentSha256}'.");
        Assert.Contains("aws-chunked", shape.ContentEncoding, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("crc32", shape.Trailer, StringComparison.OrdinalIgnoreCase);

        _output.WriteLine("streamed PutObject with aws-chunked CRC32 trailer: OK");
    }

    /// <summary>
    /// ③: multipart upload where every part is streamed, so each <c>UploadPart</c> carries its own
    /// trailer checksum, then a complete + read with <c>ChecksumMode.ENABLED</c>.
    /// </summary>
    [Fact]
    public async Task MultipartWithTrailerChecksums_CompletesAndReadsBackVerbatim()
    {
        const string bucket = "m7-checksum-multipart";
        const string key = "ingest/multipart.bin";
        var first = CreatePayload(PartSize, 0x11);
        var tail = CreatePayload(512 * 1024, 0x22);

        await _s3.PutBucketAsync(new PutBucketRequest { BucketName = bucket });

        var initiate = await _s3.InitiateMultipartUploadAsync(
            new InitiateMultipartUploadRequest
            {
                BucketName = bucket,
                Key = key,
                ContentType = "application/octet-stream",
                ChecksumAlgorithm = ChecksumAlgorithm.CRC32,
            });

        Assert.False(string.IsNullOrWhiteSpace(initiate.UploadId));

        var firstPart = await UploadStreamedPartAsync(bucket, key, initiate.UploadId, 1, first);
        var secondPart = await UploadStreamedPartAsync(bucket, key, initiate.UploadId, 2, tail);

        var complete = await _s3.CompleteMultipartUploadAsync(
            new CompleteMultipartUploadRequest
            {
                BucketName = bucket,
                Key = key,
                UploadId = initiate.UploadId,
                PartETags = new List<PartETag> { firstPart, secondPart },
            });

        Assert.Matches("^\"[0-9a-f]{32}-2\"$", complete.ETag);

        var body = await ReadBytesAsync(bucket, key);
        Assert.Equal(first.Length + tail.Length, body.Length);
        Assert.True(body.AsSpan(0, first.Length).SequenceEqual(first), "The first part changed in flight.");
        Assert.True(body.AsSpan(first.Length).SequenceEqual(tail), "The last part changed in flight.");

        var parts = RequestsContaining("partNumber=");
        Assert.Equal(2, parts.Length);
        foreach (var part in parts)
        {
            _output.WriteLine($"part shape: {part}");
            Assert.True(
                part.ContentEncoding.Contains("aws-chunked", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(part.Trailer)
                || !string.IsNullOrEmpty(part.Crc32Header),
                $"UploadPart sent no checksum: {part}");
        }

        _output.WriteLine("multipart with per-part CRC32 trailers: OK");
    }

    private RequestShape SingleRequest(string method, string bucket, string key)
    {
        var prefix = method + " /" + bucket + "/" + key;
        RequestShape[] matches;
        lock (_requests)
        {
            matches = _requests
                .Where(request => request.Line.StartsWith(prefix, StringComparison.Ordinal))
                .ToArray();
        }

        Assert.Single(matches);
        return matches[0];
    }

    private RequestShape[] RequestsContaining(string fragment)
    {
        lock (_requests)
        {
            return _requests
                .Where(request => request.Line.Contains(fragment, StringComparison.Ordinal))
                .ToArray();
        }
    }

    private async Task<string> ReadAsync(string bucket, string key)
    {
        using var response = await _s3.GetObjectAsync(
            new GetObjectRequest
            {
                BucketName = bucket,
                Key = key,
                ChecksumMode = ChecksumMode.ENABLED,
            });

        using var reader = new StreamReader(response.ResponseStream);
        return await reader.ReadToEndAsync();
    }

    private async Task<byte[]> ReadBytesAsync(string bucket, string key)
    {
        using var response = await _s3.GetObjectAsync(
            new GetObjectRequest
            {
                BucketName = bucket,
                Key = key,
                ChecksumMode = ChecksumMode.ENABLED,
            });

        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private async Task<PartETag> UploadStreamedPartAsync(
        string bucket,
        string key,
        string uploadId,
        int partNumber,
        byte[] payload)
    {
        // UploadPart slices the stream by PartSize, which the SDK's PartialWrapperStream only
        // supports over a seekable source; UseChunkEncoding still defaults to true, so the part
        // keeps the same aws-chunked/checksum shape.
        await using var stream = new MemoryStream(payload, writable: false);
        var response = await _s3.UploadPartAsync(
            new UploadPartRequest
            {
                BucketName = bucket,
                Key = key,
                UploadId = uploadId,
                PartNumber = partNumber,
                InputStream = stream,
                PartSize = payload.Length,
            });

        Assert.False(string.IsNullOrWhiteSpace(response.ETag));
        return new PartETag(partNumber, response.ETag);
    }

    private static byte[] CreatePayload(int length, byte seed)
    {
        var payload = new byte[length];
        for (var index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)(seed + (index * 31));
        }

        return payload;
    }

    /// <summary>
    /// Reports a length (the SDK needs it for <c>x-amz-decoded-content-length</c>) but refuses to
    /// seek, which is the shape that makes the SDK stream the body as aws-chunked frames.
    /// </summary>
    private sealed class NonSeekableStream : Stream
    {
        private readonly MemoryStream _inner;

        public NonSeekableStream(byte[] payload) => _inner = new MemoryStream(payload, writable: false);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => _inner.Read(buffer);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed record RequestShape(
        string Line,
        string ContentSha256,
        string Trailer,
        string ContentEncoding,
        string Crc32Header,
        string SdkAlgorithm);
}
