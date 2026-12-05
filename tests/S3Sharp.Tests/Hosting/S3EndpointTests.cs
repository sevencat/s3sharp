using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using S3Sharp.Hosting;
using S3Sharp.Protocol.S3.Serialization;
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Drives the S3 data plane through the real dispatcher: every request is signed the way a
/// client signs it, resolved by the address resolver, and served by the endpoint over the
/// in-memory metadata store and a single full-copy disk.
/// </summary>
public sealed class S3EndpointTests : IAsyncLifetime
{
    private const string AccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string SecretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string HostName = "localhost:5000";
    private const string Region = "us-east-1";
    private const string BucketName = "photos";

    private const string StreamingSignedPayload = "STREAMING-AWS4-HMAC-SHA256-PAYLOAD";

    private static readonly DateTimeOffset Timestamp = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly string DateStamp = Timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    private static readonly string AmzDate = Timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-endpoint-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;
    private readonly XlObjectStore _objects;

    public S3EndpointTests()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });

        _objects = new XlObjectStore(_directory, _store);

        _store.PutAccessKeyAsync(
                new AccessKeyRecord(
                    AccessKeyId,
                    SecretAccessKey,
                    AccessKeyStatus.Enabled,
                    IsRoot: true,
                    "test",
                    Timestamp.ToUnixTimeMilliseconds(),
                    ExpiresAtMs: null))
            .GetAwaiter()
            .GetResult();

        _store.CreateBucketAsync(
                new BucketRecord(BucketName, AccessKeyId, Timestamp.ToUnixTimeMilliseconds(), BucketVersioning.Off, false))
            .GetAwaiter()
            .GetResult();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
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
    public async Task PutThenGet_RoundTripsBytesAndMetadata()
    {
        var payload = CreatePayload(4096);
        var put = await SendAsync(
            "PUT",
            "/photos/cat.jpg",
            payload,
            headers: new Dictionary<string, string>
            {
                ["Content-Type"] = "image/jpeg",
                ["x-amz-meta-dock-sn"] = "DOCK-1",
            });

        Assert.Equal(StatusCodes.Status200OK, put.Status);
        var etag = $"\u0022{Convert.ToHexString(MD5.HashData(payload)).ToLowerInvariant()}\u0022";
        Assert.Equal(etag, put.Headers["ETag"].ToString());

        var get = await SendAsync("GET", "/photos/cat.jpg");
        Assert.Equal(StatusCodes.Status200OK, get.Status);
        Assert.Equal(payload, get.Body);
        Assert.Equal(etag, get.Headers["ETag"].ToString());
        Assert.Equal("image/jpeg", get.ContentType);
        Assert.Equal("DOCK-1", get.Headers["x-amz-meta-dock-sn"].ToString());

        var head = await SendAsync("HEAD", "/photos/cat.jpg");
        Assert.Equal(StatusCodes.Status200OK, head.Status);
        Assert.Empty(head.Body);
        Assert.Equal(payload.Length, (int)head.ContentLength!.Value);
        Assert.Equal(etag, head.Headers["ETag"].ToString());
        Assert.Equal("image/jpeg", head.ContentType);
        Assert.Equal("DOCK-1", head.Headers["x-amz-meta-dock-sn"].ToString());
    }

    [Fact]
    public async Task RangeRequest_Returns206WithSlice()
    {
        var payload = CreatePayload(1024);
        await SendAsync("PUT", "/photos/video.bin", payload);

        var response = await SendAsync(
            "GET",
            "/photos/video.bin",
            headers: new Dictionary<string, string> { ["Range"] = "bytes=10-19" });

        Assert.Equal(StatusCodes.Status206PartialContent, response.Status);
        Assert.Equal(payload[10..20], response.Body);
        Assert.Equal($"bytes 10-19/{payload.Length}", response.Headers["Content-Range"].ToString());
    }

    [Fact]
    public async Task ListObjectsV2_PaginatesWithDelimiter()
    {
        var keys = new[]
        {
            "logs/2024/a.txt", "logs/2024/b.txt", "logs/2025/c.txt", "top.txt",
        };

        foreach (var key in keys)
        {
            var put = await SendAsync("PUT", "/photos/" + key, CreatePayload(16));
            Assert.Equal(StatusCodes.Status200OK, put.Status);
        }

        var first = await SendAsync(
            "GET",
            "/photos",
            query: new[] { Pair("list-type", "2"), Pair("delimiter", "/"), Pair("max-keys", "1") });

        Assert.Equal(StatusCodes.Status200OK, first.Status);
        var firstDocument = XDocument.Parse(first.Text);
        Assert.Equal("true", Element(firstDocument, "IsTruncated"));
        Assert.Equal(new[] { "logs/" }, CommonPrefixes(firstDocument));
        Assert.Empty(Contents(firstDocument));

        var token = Element(firstDocument, "NextContinuationToken");
        Assert.False(string.IsNullOrEmpty(token));

        var second = await SendAsync(
            "GET",
            "/photos",
            query: new[]
            {
                Pair("list-type", "2"),
                Pair("delimiter", "/"),
                Pair("max-keys", "1"),
                Pair("continuation-token", token),
            });

        Assert.Equal(StatusCodes.Status200OK, second.Status);
        var secondDocument = XDocument.Parse(second.Text);
        Assert.Equal("false", Element(secondDocument, "IsTruncated"));
        Assert.Equal(new[] { "top.txt" }, Contents(secondDocument));
        Assert.Empty(CommonPrefixes(secondDocument));
    }

    [Fact]
    public async Task CopyObject_CopiesBytesMetadataAndETag()
    {
        var payload = CreatePayload(2048);
        var put = await SendAsync(
            "PUT",
            "/photos/source.bin",
            payload,
            headers: new Dictionary<string, string>
            {
                ["Content-Type"] = "application/x-test",
                ["x-amz-meta-tag"] = "original",
            });
        var sourceETag = put.Headers["ETag"].ToString();

        var copy = await SendAsync(
            "PUT",
            "/photos/target.bin",
            headers: new Dictionary<string, string>
            {
                ["x-amz-copy-source"] = "/photos/source.bin",
            });

        Assert.Equal(StatusCodes.Status200OK, copy.Status);
        Assert.Equal(sourceETag, Element(XDocument.Parse(copy.Text), "ETag"));

        var get = await SendAsync("GET", "/photos/target.bin");
        Assert.Equal(StatusCodes.Status200OK, get.Status);
        Assert.Equal(payload, get.Body);
        Assert.Equal("application/x-test", get.ContentType);
        Assert.Equal("original", get.Headers["x-amz-meta-tag"].ToString());
    }

    [Fact]
    public async Task CopyObject_WithReplaceDirective_SwapsMetadataButKeepsBytes()
    {
        var payload = CreatePayload(512);
        await SendAsync(
            "PUT",
            "/photos/replace-source.bin",
            payload,
            headers: new Dictionary<string, string>
            {
                ["Content-Type"] = "application/x-test",
                ["x-amz-meta-tag"] = "original",
            });

        var copy = await SendAsync(
            "PUT",
            "/photos/replace-target.bin",
            headers: new Dictionary<string, string>
            {
                ["x-amz-copy-source"] = "/photos/replace-source.bin",
                ["x-amz-metadata-directive"] = "REPLACE",
                ["Content-Type"] = "text/plain",
                ["x-amz-meta-tag"] = "replaced",
            });

        Assert.Equal(StatusCodes.Status200OK, copy.Status);

        var get = await SendAsync("GET", "/photos/replace-target.bin");
        Assert.Equal(payload, get.Body);
        Assert.Equal("text/plain", get.ContentType);
        Assert.Equal("replaced", get.Headers["x-amz-meta-tag"].ToString());
    }

    [Fact]
    public async Task CopyObject_OntoItselfWithReplace_KeepsThePayloadReadable()
    {
        var payload = CreatePayload(300);
        await SendAsync(
            "PUT",
            "/photos/self.bin",
            payload,
            headers: new Dictionary<string, string> { ["x-amz-meta-tag"] = "before" });

        var copy = await SendAsync(
            "PUT",
            "/photos/self.bin",
            headers: new Dictionary<string, string>
            {
                ["x-amz-copy-source"] = "/photos/self.bin",
                ["x-amz-metadata-directive"] = "REPLACE",
                ["x-amz-meta-tag"] = "after",
            });

        Assert.Equal(StatusCodes.Status200OK, copy.Status);

        var get = await SendAsync("GET", "/photos/self.bin");
        Assert.Equal(StatusCodes.Status200OK, get.Status);
        Assert.Equal(payload, get.Body);
        Assert.Equal("after", get.Headers["x-amz-meta-tag"].ToString());
    }

    [Fact]
    public async Task CopyObject_OfMissingSource_Returns404NoSuchKey()
    {
        var copy = await SendAsync(
            "PUT",
            "/photos/nowhere.bin",
            headers: new Dictionary<string, string>
            {
                ["x-amz-copy-source"] = "/photos/missing.bin",
            });

        Assert.Equal(StatusCodes.Status404NotFound, copy.Status);
        Assert.Equal(S3ErrorCodes.NoSuchKey, ErrorCodeOf(copy));
    }

    [Fact]
    public async Task CopyObject_WithFailedIfMatch_Returns412()
    {
        await SendAsync("PUT", "/photos/guarded.bin", CreatePayload(64));

        var copy = await SendAsync(
            "PUT",
            "/photos/guarded-copy.bin",
            headers: new Dictionary<string, string>
            {
                ["x-amz-copy-source"] = "/photos/guarded.bin",
                ["x-amz-copy-source-if-match"] = "\u0022deadbeefdeadbeefdeadbeefdeadbeef\u0022",
            });

        Assert.Equal(StatusCodes.Status412PreconditionFailed, copy.Status);
        Assert.Equal(S3ErrorCodes.PreconditionFailed, ErrorCodeOf(copy));
    }

    [Fact]
    public async Task ListObjectsV1_PaginatesWithNextMarker()
    {
        foreach (var key in new[] { "logs/2024/a.txt", "logs/2024/b.txt", "logs/2025/c.txt", "top.txt" })
        {
            var put = await SendAsync("PUT", "/photos/" + key, CreatePayload(16));
            Assert.Equal(StatusCodes.Status200OK, put.Status);
        }

        var first = await SendAsync(
            "GET",
            "/photos",
            query: new[] { Pair("delimiter", "/"), Pair("max-keys", "1") });

        Assert.Equal(StatusCodes.Status200OK, first.Status);
        var firstDocument = XDocument.Parse(first.Text);
        Assert.Equal("true", Element(firstDocument, "IsTruncated"));
        Assert.Equal(new[] { "logs/" }, CommonPrefixes(firstDocument));
        Assert.Empty(Contents(firstDocument));

        var marker = Element(firstDocument, "NextMarker");
        Assert.False(string.IsNullOrEmpty(marker));

        var second = await SendAsync(
            "GET",
            "/photos",
            query: new[] { Pair("delimiter", "/"), Pair("max-keys", "1"), Pair("marker", marker) });

        Assert.Equal(StatusCodes.Status200OK, second.Status);
        var secondDocument = XDocument.Parse(second.Text);
        Assert.Equal("false", Element(secondDocument, "IsTruncated"));
        Assert.Equal(new[] { "top.txt" }, Contents(secondDocument));
        Assert.Empty(CommonPrefixes(secondDocument));
    }

    [Fact]
    public async Task ListObjectsV1_ResumesFromAPlainKeyMarker()
    {
        foreach (var key in new[] { "a.txt", "b.txt", "c.txt" })
        {
            await SendAsync("PUT", "/photos/" + key, CreatePayload(8));
        }

        var page = await SendAsync("GET", "/photos", query: new[] { Pair("marker", "a.txt") });

        Assert.Equal(StatusCodes.Status200OK, page.Status);
        Assert.Equal(new[] { "b.txt", "c.txt" }, Contents(XDocument.Parse(page.Text)));
    }

    [Fact]
    public async Task ListObjectVersions_ReportsOneNullVersionPerObject()
    {
        await SendAsync("PUT", "/photos/versioned.txt", CreatePayload(32));

        var response = await SendAsync("GET", "/photos", query: new[] { Pair("versions", string.Empty) });

        Assert.Equal(StatusCodes.Status200OK, response.Status);
        var document = XDocument.Parse(response.Text);
        Assert.Equal("false", Element(document, "IsTruncated"));

        var version = Assert.Single(
            document.Root!.Elements(S3Xml.Namespace + "Version").ToArray());
        Assert.Equal("versioned.txt", version.Element(S3Xml.Namespace + "Key")!.Value);
        Assert.Equal("null", version.Element(S3Xml.Namespace + "VersionId")!.Value);
        Assert.Equal("true", version.Element(S3Xml.Namespace + "IsLatest")!.Value);
    }

    [Fact]
    public async Task ListObjectVersions_OnAnEmptyBucket_ReturnsAnEmptyListing()
    {
        var response = await SendAsync("GET", "/photos", query: new[] { Pair("versions", string.Empty) });

        Assert.Equal(StatusCodes.Status200OK, response.Status);
        var document = XDocument.Parse(response.Text);
        Assert.Empty(document.Root!.Elements(S3Xml.Namespace + "Version"));
        Assert.Equal("false", Element(document, "IsTruncated"));
    }

    [Fact]
    public async Task Delete_RemovesTheObjectAndThenReturns404()
    {
        await SendAsync("PUT", "/photos/gone.txt", CreatePayload(64));

        var delete = await SendAsync("DELETE", "/photos/gone.txt");
        Assert.Equal(StatusCodes.Status204NoContent, delete.Status);

        var get = await SendAsync("GET", "/photos/gone.txt");
        Assert.Equal(StatusCodes.Status404NotFound, get.Status);
        Assert.Equal(S3ErrorCodes.NoSuchKey, ErrorCodeOf(get));
    }

    [Fact]
    public async Task AwsChunkedPut_StoresTheDecodedPayload()
    {
        var payload = CreatePayload(10_000);

        var put = await SendAsync(
            "PUT",
            "/photos/chunked.bin",
            headers: new Dictionary<string, string>
            {
                ["x-amz-decoded-content-length"] = payload.Length.ToString(CultureInfo.InvariantCulture),
            },
            payloadHash: StreamingSignedPayload,
            bodyFactory: seed => BuildSignedChunkedBody(payload, seed));

        Assert.Equal(StatusCodes.Status200OK, put.Status);

        var get = await SendAsync("GET", "/photos/chunked.bin");
        Assert.Equal(StatusCodes.Status200OK, get.Status);
        Assert.Equal(payload, get.Body);
    }

    [Fact]
    public async Task ConditionalGet_Returns304WhenTheETagMatches()
    {
        var payload = CreatePayload(128);
        var put = await SendAsync("PUT", "/photos/cond.txt", payload);
        var etag = put.Headers["ETag"].ToString();

        var notModified = await SendAsync(
            "GET",
            "/photos/cond.txt",
            headers: new Dictionary<string, string> { ["If-None-Match"] = etag });
        Assert.Equal(StatusCodes.Status304NotModified, notModified.Status);
        Assert.Empty(notModified.Body);

        var failed = await SendAsync(
            "GET",
            "/photos/cond.txt",
            headers: new Dictionary<string, string> { ["If-Match"] = "\u0022nope\u0022" });
        Assert.Equal(StatusCodes.Status412PreconditionFailed, failed.Status);
    }

    [Fact]
    public async Task MultipartUpload_CompletesWithCompositeETagAndReadableObject()
    {
        var first = CreatePayload(5 * 1024);
        var second = CreatePayload(7 * 1024 + 3);

        var uploadId = await CreateMultipartUploadAsync("/photos/multi.bin");
        var etag1 = await UploadPartAsync("/photos/multi.bin", uploadId, 1, first);
        var etag2 = await UploadPartAsync("/photos/multi.bin", uploadId, 2, second);

        var list = await SendAsync(
            "GET",
            "/photos/multi.bin",
            query: new[] { Pair("uploadId", uploadId) });
        Assert.Equal(StatusCodes.Status200OK, list.Status);
        var listed = XDocument.Parse(list.Text).Root!.Elements(S3Xml.Namespace + "Part").ToArray();
        Assert.Equal(2, listed.Length);
        Assert.Equal(etag1, listed[0].Element(S3Xml.Namespace + "ETag")!.Value);

        var complete = await SendAsync(
            "POST",
            "/photos/multi.bin",
            Encoding.UTF8.GetBytes(CompleteBody((1, etag1), (2, etag2))),
            query: new[] { Pair("uploadId", uploadId) });
        Assert.Equal(StatusCodes.Status200OK, complete.Status);

        var composite = CompositeETag(first, second);
        Assert.Equal($"\u0022{composite}\u0022", Element(XDocument.Parse(complete.Text), "ETag"));

        var get = await SendAsync("GET", "/photos/multi.bin");
        Assert.Equal(StatusCodes.Status200OK, get.Status);
        Assert.Equal(first.Concat(second).ToArray(), get.Body);
        Assert.Equal($"\u0022{composite}\u0022", get.Headers["ETag"].ToString());
        Assert.Equal(first.Length + second.Length, (int)get.ContentLength!.Value);

        var after = await SendAsync(
            "GET",
            "/photos/multi.bin",
            query: new[] { Pair("uploadId", uploadId) });
        Assert.Equal(StatusCodes.Status404NotFound, after.Status);
        Assert.Equal(S3ErrorCodes.NoSuchUpload, ErrorCodeOf(after));
    }

    [Fact]
    public async Task AbortMultipartUpload_DiscardsPartsAndTheUpload()
    {
        var uploadId = await CreateMultipartUploadAsync("/photos/aborted.bin");
        await UploadPartAsync("/photos/aborted.bin", uploadId, 1, CreatePayload(256));

        var abort = await SendAsync(
            "DELETE",
            "/photos/aborted.bin",
            query: new[] { Pair("uploadId", uploadId) });
        Assert.Equal(StatusCodes.Status204NoContent, abort.Status);

        var list = await SendAsync(
            "GET",
            "/photos/aborted.bin",
            query: new[] { Pair("uploadId", uploadId) });
        Assert.Equal(StatusCodes.Status404NotFound, list.Status);
        Assert.Equal(S3ErrorCodes.NoSuchUpload, ErrorCodeOf(list));

        var uploads = await SendAsync("GET", "/photos", query: new[] { Pair("uploads", string.Empty) });
        Assert.Equal(StatusCodes.Status200OK, uploads.Status);
        Assert.Empty(XDocument.Parse(uploads.Text).Root!.Elements(S3Xml.Namespace + "Upload"));
    }

    [Fact]
    public async Task CompleteMultipartUpload_RejectsAMismatchedETagWithInvalidPart()
    {
        var uploadId = await CreateMultipartUploadAsync("/photos/tampered.bin");
        await UploadPartAsync("/photos/tampered.bin", uploadId, 1, CreatePayload(128));

        var complete = await SendAsync(
            "POST",
            "/photos/tampered.bin",
            Encoding.UTF8.GetBytes(CompleteBody((1, "\"00000000000000000000000000000000\""))),
            query: new[] { Pair("uploadId", uploadId) });

        Assert.Equal(StatusCodes.Status400BadRequest, complete.Status);
        Assert.Equal(S3ErrorCodes.InvalidPart, ErrorCodeOf(complete));
    }

    [Fact]
    public async Task CompleteMultipartUpload_RejectsADescendingPartList()
    {
        var uploadId = await CreateMultipartUploadAsync("/photos/order.bin");
        var etag1 = await UploadPartAsync("/photos/order.bin", uploadId, 1, CreatePayload(64));
        var etag2 = await UploadPartAsync("/photos/order.bin", uploadId, 2, CreatePayload(64));

        var complete = await SendAsync(
            "POST",
            "/photos/order.bin",
            Encoding.UTF8.GetBytes(CompleteBody((2, etag2), (1, etag1))),
            query: new[] { Pair("uploadId", uploadId) });

        Assert.Equal(StatusCodes.Status400BadRequest, complete.Status);
        Assert.Equal(S3ErrorCodes.InvalidPartOrder, ErrorCodeOf(complete));
    }

    [Fact]
    public async Task ListMultipartUploads_ShowsUnfinishedUploadsAndPaginates()
    {
        var first = await CreateMultipartUploadAsync("/photos/a.bin");
        var second = await CreateMultipartUploadAsync("/photos/b.bin");

        var all = await SendAsync("GET", "/photos", query: new[] { Pair("uploads", string.Empty) });
        Assert.Equal(StatusCodes.Status200OK, all.Status);
        var allDocument = XDocument.Parse(all.Text);
        Assert.Equal(
            new[] { "a.bin", "b.bin" },
            allDocument.Root!.Elements(S3Xml.Namespace + "Upload")
                .Select(element => element.Element(S3Xml.Namespace + "Key")!.Value)
                .ToArray());
        Assert.Equal("false", Element(allDocument, "IsTruncated"));

        var page = await SendAsync(
            "GET",
            "/photos",
            query: new[] { Pair("uploads", string.Empty), Pair("max-uploads", "1") });
        Assert.Equal(StatusCodes.Status200OK, page.Status);
        var pageDocument = XDocument.Parse(page.Text);
        Assert.Equal("true", Element(pageDocument, "IsTruncated"));
        Assert.Single(pageDocument.Root!.Elements(S3Xml.Namespace + "Upload"));
        Assert.Equal(first, Element(pageDocument, "NextUploadIdMarker"));

        var next = await SendAsync(
            "GET",
            "/photos",
            query: new[]
            {
                Pair("uploads", string.Empty),
                Pair("max-uploads", "1"),
                Pair("key-marker", "a.bin"),
                Pair("upload-id-marker", first),
            });
        Assert.Equal(StatusCodes.Status200OK, next.Status);
        var nextDocument = XDocument.Parse(next.Text);
        var remaining = nextDocument.Root!.Elements(S3Xml.Namespace + "Upload").ToArray();
        Assert.Single(remaining);
        Assert.Equal("b.bin", remaining[0].Element(S3Xml.Namespace + "Key")!.Value);
        Assert.Equal(second, remaining[0].Element(S3Xml.Namespace + "UploadId")!.Value);
    }

    [Fact]
    public async Task GetBucketLocation_ReturnsAnEmptyConstraintForAnExistingBucket()
    {
        var response = await SendAsync(
            "GET",
            "/photos",
            query: new[] { Pair("location", string.Empty) });

        Assert.Equal(StatusCodes.Status200OK, response.Status);
        var document = XDocument.Parse(response.Text);
        Assert.Equal("LocationConstraint", document.Root!.Name.LocalName);
        Assert.Equal(S3Xml.Namespace, document.Root.Name.Namespace);
        Assert.Empty(document.Root.Value);
    }

    [Fact]
    public async Task GetBucketLocation_ReturnsNoSuchBucketForAnUnknownBucket()
    {
        var response = await SendAsync(
            "GET",
            "/missing",
            query: new[] { Pair("location", string.Empty) });

        Assert.Equal(StatusCodes.Status404NotFound, response.Status);
        Assert.Equal(S3ErrorCodes.NoSuchBucket, ErrorCodeOf(response));
    }

    [Fact]
    public async Task DeleteObjects_DeletesEveryListedKeyAndEchoesTheResult()
    {
        await SendAsync("PUT", "/photos/one.bin", CreatePayload(64));
        await SendAsync("PUT", "/photos/two.bin", CreatePayload(64));

        var body = Encoding.UTF8.GetBytes(
            "<Delete xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">"
            + "<Object><Key>one.bin</Key></Object>"
            + "<Object><Key>two.bin</Key></Object>"
            + "<Object><Key>never-created.bin</Key></Object>"
            + "</Delete>");

        var response = await SendAsync(
            "POST",
            "/photos",
            body,
            query: new[] { Pair("delete", string.Empty) });

        Assert.Equal(StatusCodes.Status200OK, response.Status);
        var document = XDocument.Parse(response.Text);
        Assert.Equal(
            new[] { "one.bin", "two.bin", "never-created.bin" },
            document.Root!.Elements(S3Xml.Namespace + "Deleted")
                .Select(element => element.Element(S3Xml.Namespace + "Key")!.Value)
                .ToArray());
        Assert.Empty(document.Root.Elements(S3Xml.Namespace + "Error"));

        var head = await SendAsync("HEAD", "/photos/one.bin");
        Assert.Equal(StatusCodes.Status404NotFound, head.Status);
    }

    [Fact]
    public async Task DeleteObjects_RejectsAMalformedBody()
    {
        var response = await SendAsync(
            "POST",
            "/photos",
            Encoding.UTF8.GetBytes("<Delete><Object></Delete>"),
            query: new[] { Pair("delete", string.Empty) });

        Assert.Equal(StatusCodes.Status400BadRequest, response.Status);
        Assert.Equal(S3ErrorCodes.MalformedXML, ErrorCodeOf(response));
    }

    /// <summary>
    /// The second request is fired while the first still holds the only permit,
    /// so it is rejected instead of queued: 503 with a Retry-After hint. When the
    /// first one is released it finishes normally — the limit never cuts off a
    /// transfer that was already admitted.
    /// </summary>
    [Fact]
    public async Task RateLimit_RejectsTheExtraConcurrentRequestWithSlowDown()
    {
        await using var provider = BuildProvider(options =>
            options.DataPlaneRateLimit = new S3DataPlaneRateLimitOptions
            {
                Enabled = true,
                MaxConcurrentRequests = 1,
                QueueTimeout = TimeSpan.Zero,
                RetryAfter = TimeSpan.FromSeconds(1),
            });

        var payload = CreatePayload(256 * 1024);
        var gated = new GatedStream(payload);
        var admitted = SendAsync(
            "PUT",
            "/photos/slow.bin",
            payload,
            provider: provider,
            bodyStream: gated);

        await gated.Started.WaitAsync(TimeSpan.FromSeconds(10));

        var rejected = await SendAsync("GET", "/photos/slow.bin", provider: provider);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, rejected.Status);
        Assert.Equal(S3ErrorCodes.SlowDown, ErrorCodeOf(rejected));
        Assert.Equal("1", rejected.Headers["Retry-After"].ToString());
        Assert.False(string.IsNullOrEmpty(rejected.Headers["x-amz-request-id"].ToString()));

        gated.Release();
        var completed = await admitted;
        Assert.Equal(StatusCodes.Status200OK, completed.Status);
    }

    /// <summary>
    /// With the limit off the same overlap succeeds twice: the default path must
    /// behave exactly as it did before the limiter existed.
    /// </summary>
    [Fact]
    public async Task RateLimit_DisabledLetsConcurrentRequestsThrough()
    {
        await using var provider = BuildProvider();

        var payload = CreatePayload(256 * 1024);
        var gated = new GatedStream(payload);
        var first = SendAsync(
            "PUT",
            "/photos/first.bin",
            payload,
            provider: provider,
            bodyStream: gated);

        await gated.Started.WaitAsync(TimeSpan.FromSeconds(10));

        var second = await SendAsync("PUT", "/photos/second.bin", CreatePayload(1024), provider: provider);
        Assert.Equal(StatusCodes.Status200OK, second.Status);

        gated.Release();
        Assert.Equal(StatusCodes.Status200OK, (await first).Status);
    }

    private async Task<string> CreateMultipartUploadAsync(string path)
    {
        var response = await SendAsync(
            "POST",
            path,
            query: new[] { Pair("uploads", string.Empty) });
        Assert.Equal(StatusCodes.Status200OK, response.Status);

        var uploadId = Element(XDocument.Parse(response.Text), "UploadId");
        Assert.False(string.IsNullOrEmpty(uploadId));
        return uploadId;
    }

    private async Task<string> UploadPartAsync(string path, string uploadId, int partNumber, byte[] payload)
    {
        var response = await SendAsync(
            "PUT",
            path,
            payload,
            query: new[]
            {
                Pair("uploadId", uploadId),
                Pair("partNumber", partNumber.ToString(CultureInfo.InvariantCulture)),
            });

        Assert.Equal(StatusCodes.Status200OK, response.Status);
        var expected = $"\u0022{Convert.ToHexString(MD5.HashData(payload)).ToLowerInvariant()}\u0022";
        Assert.Equal(expected, response.Headers["ETag"].ToString());
        return expected;
    }

    private static string CompleteBody(params (int Number, string ETag)[] parts)
    {
        var builder = new StringBuilder(
            "<CompleteMultipartUpload xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">");

        foreach (var (number, etag) in parts)
        {
            builder.Append("<Part><PartNumber>");
            builder.Append(number.ToString(CultureInfo.InvariantCulture));
            builder.Append("</PartNumber><ETag>");
            builder.Append(etag);
            builder.Append("</ETag></Part>");
        }

        builder.Append("</CompleteMultipartUpload>");
        return builder.ToString();
    }

    private static string CompositeETag(params byte[][] parts)
    {
        using var combined = new MemoryStream();
        foreach (var part in parts)
        {
            combined.Write(MD5.HashData(part));
        }

        return Convert.ToHexString(MD5.HashData(combined.ToArray())).ToLowerInvariant()
            + "-"
            + parts.Length.ToString(CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task AnonymousGet_WithoutABucketPolicy_Is403()
    {
        await SendAsync("PUT", "/photos/public.txt", CreatePayload(32));

        var get = await SendAnonymousAsync("GET", "/photos/public.txt");

        Assert.Equal(StatusCodes.Status403Forbidden, get.Status);
        Assert.Equal(S3ErrorCodes.AccessDenied, ErrorCodeOf(get));
    }

    [Fact]
    public async Task AnonymousGet_ReadsAnObjectTheBucketPolicyOpensToEveryone()
    {
        var payload = CreatePayload(2048);
        var put = await SendAsync(
            "PUT",
            "/photos/public.txt",
            payload,
            headers: new Dictionary<string, string> { ["Content-Type"] = "text/plain" });
        SetBucketPolicy(PublicReadPolicy());

        var get = await SendAnonymousAsync("GET", "/photos/public.txt");

        Assert.Equal(StatusCodes.Status200OK, get.Status);
        Assert.Equal(payload, get.Body);
        Assert.Equal("text/plain", get.ContentType);
        Assert.Equal(put.Headers["ETag"].ToString(), get.Headers["ETag"].ToString());

        var head = await SendAnonymousAsync("HEAD", "/photos/public.txt");
        Assert.Equal(StatusCodes.Status200OK, head.Status);
        Assert.Empty(head.Body);
        Assert.Equal(payload.Length, (int)head.ContentLength!.Value);
    }

    [Fact]
    public async Task AnonymousGet_OnAMissingKey_Is403WithoutListBucket()
    {
        SetBucketPolicy(PublicReadPolicy());

        var get = await SendAnonymousAsync("GET", "/photos/missing.txt");

        Assert.Equal(StatusCodes.Status403Forbidden, get.Status);
        Assert.Equal(S3ErrorCodes.AccessDenied, ErrorCodeOf(get));
    }

    [Fact]
    public async Task AnonymousGet_OnAMissingKey_Is404WhenThePolicyAlsoGrantsListBucket()
    {
        SetBucketPolicy("""
            {"Statement":[{"Effect":"Allow","Principal":"*","Action":["s3:GetObject","s3:ListBucket"],
              "Resource":["arn:aws:s3:::photos/*","arn:aws:s3:::photos"]}]}
            """);

        var get = await SendAnonymousAsync("GET", "/photos/missing.txt");
        Assert.Equal(StatusCodes.Status404NotFound, get.Status);
        Assert.Equal(S3ErrorCodes.NoSuchKey, ErrorCodeOf(get));

        var list = await SendAnonymousAsync("GET", "/photos");
        Assert.Equal(StatusCodes.Status200OK, list.Status);
    }

    [Fact]
    public async Task AnonymousGet_HonoursAnExplicitDeny()
    {
        await SendAsync("PUT", "/photos/private/secret.txt", CreatePayload(16));
        SetBucketPolicy("""
            {"Statement":[
              {"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"},
              {"Effect":"Deny","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/private/*"}
            ]}
            """);

        var denied = await SendAnonymousAsync("GET", "/photos/private/secret.txt");

        Assert.Equal(StatusCodes.Status403Forbidden, denied.Status);
        Assert.Equal(S3ErrorCodes.AccessDenied, ErrorCodeOf(denied));
    }

    [Fact]
    public async Task AnonymousGet_IgnoresAStatementForAnotherPrincipal()
    {
        await SendAsync("PUT", "/photos/scoped.txt", CreatePayload(16));
        SetBucketPolicy("""
            {"Statement":[{"Effect":"Allow","Principal":{"AWS":"arn:aws:iam::111122223333:user/a"},
              "Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"}]}
            """);

        var get = await SendAnonymousAsync("GET", "/photos/scoped.txt");

        Assert.Equal(StatusCodes.Status403Forbidden, get.Status);
    }

    [Fact]
    public async Task AnonymousWrite_IsDeniedEvenWhenThePolicyAllowsIt()
    {
        SetBucketPolicy("""
            {"Statement":[{"Effect":"Allow","Principal":"*","Action":"s3:*",
              "Resource":["arn:aws:s3:::photos/*","arn:aws:s3:::photos"]}]}
            """);

        var put = await SendAnonymousAsync("PUT", "/photos/drop.txt");
        Assert.Equal(StatusCodes.Status403Forbidden, put.Status);
        Assert.Equal(S3ErrorCodes.AccessDenied, ErrorCodeOf(put));

        var delete = await SendAnonymousAsync("DELETE", "/photos/drop.txt");
        Assert.Equal(StatusCodes.Status403Forbidden, delete.Status);
    }

    [Fact]
    public async Task APublicBucket_DoesNotChangeSignedRequests()
    {
        SetBucketPolicy(PublicReadPolicy());
        var payload = CreatePayload(64);

        var put = await SendAsync("PUT", "/photos/signed.txt", payload);
        Assert.Equal(StatusCodes.Status200OK, put.Status);

        var get = await SendAsync("GET", "/photos/signed.txt");
        Assert.Equal(StatusCodes.Status200OK, get.Status);
        Assert.Equal(payload, get.Body);
    }

    [Fact]
    public async Task BucketPolicy_RoundTripsAndOpensAnonymousRead()
    {
        var payload = CreatePayload(128);
        await SendAsync("PUT", "/photos/guide.txt", payload);
        var document = PublicReadPolicy();

        var put = await SendAsync(
            "PUT",
            "/photos",
            Encoding.UTF8.GetBytes(document),
            query: new[] { Pair("policy", string.Empty) },
            headers: new Dictionary<string, string> { ["Content-Type"] = "application/json" });
        Assert.Equal(StatusCodes.Status204NoContent, put.Status);

        var fetch = await SendAsync("GET", "/photos", query: new[] { Pair("policy", string.Empty) });
        Assert.Equal(StatusCodes.Status200OK, fetch.Status);
        Assert.Equal("application/json", fetch.ContentType);
        Assert.Equal(document, Encoding.UTF8.GetString(fetch.Body));

        var anonymous = await SendAnonymousAsync("GET", "/photos/guide.txt");
        Assert.Equal(StatusCodes.Status200OK, anonymous.Status);
        Assert.Equal(payload, anonymous.Body);
    }

    [Fact]
    public async Task BucketPolicy_RejectsAMalformedDocument()
    {
        var put = await SendAsync(
            "PUT",
            "/photos",
            Encoding.UTF8.GetBytes("{\"Statement\": 3}"),
            query: new[] { Pair("policy", string.Empty) });

        Assert.Equal(StatusCodes.Status400BadRequest, put.Status);
        Assert.Equal(S3ErrorCodes.MalformedPolicy, ErrorCodeOf(put));

        var missing = await SendAsync("GET", "/photos", query: new[] { Pair("policy", string.Empty) });
        Assert.Equal(StatusCodes.Status404NotFound, missing.Status);
        Assert.Equal(S3ErrorCodes.NoSuchBucketPolicy, ErrorCodeOf(missing));
    }

    [Fact]
    public async Task DeletingTheBucketPolicy_ClosesAnOpenBucketAgain()
    {
        await SendAsync("PUT", "/photos/closed.txt", CreatePayload(32));
        await SendAsync(
            "PUT",
            "/photos",
            Encoding.UTF8.GetBytes(PublicReadPolicy()),
            query: new[] { Pair("policy", string.Empty) });
        Assert.Equal(
            StatusCodes.Status200OK,
            (await SendAnonymousAsync("GET", "/photos/closed.txt")).Status);

        var delete = await SendAsync("DELETE", "/photos", query: new[] { Pair("policy", string.Empty) });
        Assert.Equal(StatusCodes.Status204NoContent, delete.Status);

        var anonymous = await SendAnonymousAsync("GET", "/photos/closed.txt");
        Assert.Equal(StatusCodes.Status403Forbidden, anonymous.Status);

        var fetch = await SendAsync("GET", "/photos", query: new[] { Pair("policy", string.Empty) });
        Assert.Equal(S3ErrorCodes.NoSuchBucketPolicy, ErrorCodeOf(fetch));
    }

    [Fact]
    public async Task Anonymous_CannotReadTheBucketPolicyItself()
    {
        await SendAsync(
            "PUT",
            "/photos",
            Encoding.UTF8.GetBytes(PublicReadPolicy()),
            query: new[] { Pair("policy", string.Empty) });

        var fetch = await SendAnonymousAsync("GET", "/photos", query: new[] { Pair("policy", string.Empty) });

        Assert.Equal(StatusCodes.Status403Forbidden, fetch.Status);
        Assert.Equal(S3ErrorCodes.AccessDenied, ErrorCodeOf(fetch));
    }

    private void SetBucketPolicy(string document)
    {
        _store.PutBucketPolicyAsync(
                new BucketPolicyRecord(BucketName, document, Timestamp.ToUnixTimeMilliseconds()))
            .GetAwaiter()
            .GetResult();
    }

    private static string PublicReadPolicy()
        => """
            {"Statement":[{"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"}]}
            """;

    /// <summary>
    /// Sends a request with no signature at all, the way a browser or an
    /// anonymous S3 client does.
    /// </summary>
    private async Task<S3Response> SendAnonymousAsync(
        string method,
        string path,
        IReadOnlyList<KeyValuePair<string, string>>? query = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var provider = BuildProvider();
        var app = new EndpointApplicationBuilder(provider);
        app.UseS3Sharp();
        var pipeline = app.Build();

        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Method = method;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString(HostName);
        context.Request.Path = path;
        if (query is { Count: > 0 })
        {
            context.Request.QueryString = QueryString.Create(
                query.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));
        }

        if (headers is not null)
        {
            foreach (var header in headers)
            {
                context.Request.Headers[header.Key] = header.Value;
            }
        }

        context.Request.Body = Stream.Null;
        context.Response.Body = new MemoryStream();

        await pipeline(context);

        context.Response.Body.Position = 0;
        using var buffer = new MemoryStream();
        await context.Response.Body.CopyToAsync(buffer);

        return new S3Response(
            context.Response.StatusCode,
            context.Response.ContentType ?? string.Empty,
            context.Response.ContentLength,
            buffer.ToArray(),
            context.Response.Headers);
    }

    private ServiceProvider BuildProvider(Action<S3SharpOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_store);
        services.AddSingleton(_objects);
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(Timestamp));
        services.AddS3Sharp(configure ?? (_ => { }));
        return services.BuildServiceProvider();
    }

    private async Task<S3Response> SendAsync(
        string method,
        string path,
        byte[]? body = null,
        IReadOnlyList<KeyValuePair<string, string>>? query = null,
        IReadOnlyDictionary<string, string>? headers = null,
        string? payloadHash = null,
        Func<string, byte[]>? bodyFactory = null,
        ServiceProvider? provider = null,
        Action<S3SharpOptions>? configure = null,
        Stream? bodyStream = null)
    {
        var pairs = query ?? Array.Empty<KeyValuePair<string, string>>();
        var hash = payloadHash ?? SigV4CanonicalRequest.ComputeSha256Hex(body ?? Array.Empty<byte>());

        var headerList = new List<KeyValuePair<string, string>> { new("Host", HostName) };
        if (headers is not null)
        {
            foreach (var header in headers)
            {
                headerList.Add(new(header.Key, header.Value));
            }
        }

        headerList.Add(new("x-amz-content-sha256", hash));
        headerList.Add(new("x-amz-date", AmzDate));

        var signedNames = headerList
            .Select(header => header.Key.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        var signature = Sign(method, path, pairs, hash, signedNames, headerList);
        var bytes = bodyFactory is null ? body ?? Array.Empty<byte>() : bodyFactory(signature);

        var owned = provider is null ? BuildProvider(configure) : null;
        var services = provider ?? owned!;

        try
        {
            var app = new EndpointApplicationBuilder(services);
            app.UseS3Sharp();
            var pipeline = app.Build();

            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Method = method;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString(HostName);
            context.Request.Path = path;
            if (pairs.Count > 0)
            {
                context.Request.QueryString = QueryString.Create(
                    pairs.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)));
            }

            if (headers is not null)
            {
                foreach (var header in headers)
                {
                    context.Request.Headers[header.Key] = header.Value;
                }
            }

            context.Request.Headers["x-amz-content-sha256"] = hash;
            context.Request.Headers["x-amz-date"] = AmzDate;
            context.Request.Headers.Authorization = AuthorizationOf(signature, signedNames);
            context.Request.Body = bodyStream ?? new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Response.Body = new MemoryStream();

            await pipeline(context);

            context.Response.Body.Position = 0;
            using var buffer = new MemoryStream();
            await context.Response.Body.CopyToAsync(buffer);

            return new S3Response(
                context.Response.StatusCode,
                context.Response.ContentType ?? string.Empty,
                context.Response.ContentLength,
                buffer.ToArray(),
                context.Response.Headers);
        }
        finally
        {
            if (owned is not null)
            {
                await owned.DisposeAsync();
            }
        }
    }

    private static string Sign(
        string method,
        string path,
        IReadOnlyList<KeyValuePair<string, string>> query,
        string payloadHash,
        IReadOnlyList<string> signedNames,
        IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        var request = new SigV4Request(method, path, query, headers);
        var canonical = SigV4CanonicalRequest.Build(request, signedNames, payloadHash);
        var scope = new SigV4CredentialScope(AccessKeyId, DateStamp, Region, "s3");
        var stringToSign = SigV4SigningKey.BuildStringToSign(AmzDate, scope, canonical);
        return SigV4SigningKey.ComputeSignature(SigningKey(), stringToSign);
    }

    private static string AuthorizationOf(string signature, IReadOnlyList<string> signedNames)
        => $"AWS4-HMAC-SHA256 Credential={AccessKeyId}/{DateStamp}/{Region}/s3/aws4_request, "
            + $"SignedHeaders={string.Join(';', signedNames)}, Signature={signature}";

    private static byte[] SigningKey()
        => SigV4SigningKey.Derive(SecretAccessKey, DateStamp, Region, "s3");

    /// <summary>
    /// Frames <paramref name="payload"/> as <c>STREAMING-AWS4-HMAC-SHA256-PAYLOAD</c>, chaining the
    /// chunk signatures from <paramref name="seed"/>, the header signature of the request itself.
    /// </summary>
    private static byte[] BuildSignedChunkedBody(byte[] payload, string seed)
    {
        var emptyHash = SigV4CanonicalRequest.ComputeSha256Hex(Array.Empty<byte>());
        var chunkSignature = ChunkSignature(seed, SigV4CanonicalRequest.ComputeSha256Hex(payload));
        var finalSignature = ChunkSignature(chunkSignature, emptyHash);

        using var framed = new MemoryStream();
        Write(framed, $"{payload.Length:x};chunk-signature={chunkSignature}\r\n");
        framed.Write(payload);
        Write(framed, "\r\n");
        Write(framed, $"0;chunk-signature={finalSignature}\r\n\r\n");
        return framed.ToArray();
    }

    private static string ChunkSignature(string previousSignature, string chunkHash)
    {
        var stringToSign =
            $"AWS4-HMAC-SHA256-PAYLOAD\n{AmzDate}\n{DateStamp}/{Region}/s3/aws4_request\n"
            + $"{previousSignature}\n{SigV4CanonicalRequest.ComputeSha256Hex(Array.Empty<byte>())}\n{chunkHash}";
        return SigV4SigningKey.ComputeSignature(SigningKey(), stringToSign);
    }

    private static void Write(Stream stream, string text)
        => stream.Write(Encoding.ASCII.GetBytes(text));

    private static KeyValuePair<string, string> Pair(string name, string value) => new(name, value);

    private static string Element(XDocument document, string name)
        => document.Root!.Element(S3Xml.Namespace + name)?.Value ?? string.Empty;

    private static string[] CommonPrefixes(XDocument document)
        => document.Root!
            .Elements(S3Xml.Namespace + "CommonPrefixes")
            .Select(element => element.Element(S3Xml.Namespace + "Prefix")!.Value)
            .ToArray();

    private static string[] Contents(XDocument document)
        => document.Root!
            .Elements(S3Xml.Namespace + "Contents")
            .Select(element => element.Element(S3Xml.Namespace + "Key")!.Value)
            .ToArray();

    // S3 error documents are unqualified (no S3 namespace), unlike the success payloads.
    private static string ErrorCodeOf(S3Response response)
        => XDocument.Parse(response.Text).Root!.Element("Code")!.Value;

    private static byte[] CreatePayload(int size)
    {
        var payload = new byte[size];
        new Random(size).NextBytes(payload);
        return payload;
    }

    private sealed record S3Response(
        int Status,
        string ContentType,
        long? ContentLength,
        byte[] Body,
        IHeaderDictionary Headers)
    {
        public string Text => Encoding.UTF8.GetString(Body);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now)
        {
            _now = now;
        }

        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>
    /// A request body that signals when the endpoint first reads it and then
    /// stalls until <see cref="Release"/> is called, which keeps a request
    /// in flight while another one is sent.
    /// </summary>
    private sealed class GatedStream : Stream
    {
        private readonly byte[] _payload;
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _position;

        public GatedStream(byte[] payload)
        {
            _payload = payload;
        }

        public Task Started => _started.Task;

        public void Release() => _release.TrySetResult();

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _payload.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            _started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return ReadInto(buffer.Span);
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            _started.TrySetResult();
            _release.Task.GetAwaiter().GetResult();
            return ReadInto(buffer.AsSpan(offset, count));
        }

        private int ReadInto(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, _payload.Length - _position);
            _payload.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
