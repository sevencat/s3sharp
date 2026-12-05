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
/// The surface a stock S3 client drives, one operation per assertion, using the
/// AWS SDK as the client under test. The milestone tests cover the paths this
/// product is sold on (pilot uploads, sessions, checksums); this file answers a
/// different question: if someone points mc, rclone or an SDK at the server
/// today, which calls answer correctly and which answer "not implemented".
/// </summary>
/// <remarks>
/// Each fact starts its own host on an ephemeral port with a throwaway metadata
/// database, so a failure names the call that broke without depending on
/// another fact having run first.
/// </remarks>
public sealed class S3ClientSurfaceTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Bucket = "compat-bucket";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-surface-" + Guid.NewGuid().ToString("N"));

    private readonly ITestOutputHelper _output;

    private MetadataDatabase _database = null!;
    private MetadataStore _store = null!;
    private XlObjectStore _objects = null!;
    private WebApplication _app = null!;
    private string _baseUrl = null!;

    public S3ClientSurfaceTests(ITestOutputHelper output) => _output = output;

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
                "surface-tests",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ExpiresAtMs: null),
            CancellationToken.None);

        _objects = new XlObjectStore(_directory, _store);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(_store);
        builder.Services.AddSingleton(_objects);
        builder.Services.AddS3Sharp();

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

    [Fact]
    public async Task BucketOperations_RoundTripThroughTheSdk()
    {
        using var s3 = CreateS3Client();

        var empty = await CallAsync(() => s3.ListBucketsAsync(), "ListBuckets before any bucket");
        Assert.DoesNotContain(empty.Buckets ?? [], bucket => bucket.BucketName == Bucket);

        await CreateBucketAsync(s3);
        _output.WriteLine($"CreateBucket {Bucket}");

        var listed = await CallAsync(() => s3.ListBucketsAsync(), "ListBuckets after CreateBucket");
        Assert.Contains(listed.Buckets ?? [], bucket => bucket.BucketName == Bucket);

        var head = await CallAsync(
            () => s3.HeadBucketAsync(new HeadBucketRequest { BucketName = Bucket }),
            "HeadBucket");
        Assert.Equal(HttpStatusCode.OK, head.HttpStatusCode);

        // Single-region deployment: clients such as mc ask this before a
        // transfer, so it must answer an empty constraint rather than an error.
        var location = await CallAsync(
            () => s3.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = Bucket }),
            "GetBucketLocation");
        Assert.Equal(HttpStatusCode.OK, location.HttpStatusCode);
        Assert.True(
            string.IsNullOrEmpty(location.Location),
            $"Expected an empty location constraint, got '{location.Location}'.");

        await CallAsync(
            () => s3.DeleteBucketAsync(new DeleteBucketRequest { BucketName = Bucket }),
            "DeleteBucket");

        var notFound = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => s3.HeadBucketAsync(new HeadBucketRequest { BucketName = Bucket }));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);

        var remaining = await CallAsync(() => s3.ListBucketsAsync(), "ListBuckets after DeleteBucket");
        Assert.DoesNotContain(remaining.Buckets ?? [], bucket => bucket.BucketName == Bucket);
    }

    [Fact]
    public async Task ObjectOperations_RoundTripThroughTheSdk()
    {
        using var s3 = CreateS3Client();
        await CreateBucketAsync(s3);

        var payload = CreatePayload(64 * 1024, 11);
        using (var body = new MemoryStream(payload, writable: false))
        {
            var put = await CallAsync(
                () => s3.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = "docs/report.bin",
                        InputStream = body,
                        ContentType = "application/octet-stream",
                        Metadata = { ["owner"] = "compat" },
                    }),
                "PutObject");
            Assert.False(string.IsNullOrWhiteSpace(put.ETag), "PutObject returned no ETag.");
        }

        var metadata = await CallAsync(
            () => s3.GetObjectMetadataAsync(
                new GetObjectMetadataRequest { BucketName = Bucket, Key = "docs/report.bin" }),
            "GetObjectMetadata");
        Assert.Equal(payload.Length, metadata.ContentLength);
        Assert.Equal("application/octet-stream", metadata.Headers.ContentType);
        Assert.Equal("compat", metadata.Metadata["owner"]);

        using (var got = await CallAsync(
                   () => s3.GetObjectAsync(
                       new GetObjectRequest { BucketName = Bucket, Key = "docs/report.bin" }),
                   "GetObject"))
        {
            using var buffer = new MemoryStream();
            await got.ResponseStream.CopyToAsync(buffer);
            Assert.Equal(payload, buffer.ToArray());
            Assert.Equal("compat", got.Metadata["owner"]);
        }

        foreach (var key in new[] { "docs/extra.bin", "root.txt" })
        {
            using var body = new MemoryStream(payload, writable: false);
            await CallAsync(
                () => s3.PutObjectAsync(
                    new PutObjectRequest { BucketName = Bucket, Key = key, InputStream = body }),
                $"PutObject {key}");
        }

        var byPrefix = await CallAsync(
            () => s3.ListObjectsV2Async(
                new ListObjectsV2Request { BucketName = Bucket, Prefix = "docs/" }),
            "ListObjectsV2 prefix");
        Assert.Equal(2, byPrefix.KeyCount);

        var byDelimiter = await CallAsync(
            () => s3.ListObjectsV2Async(
                new ListObjectsV2Request { BucketName = Bucket, Delimiter = "/" }),
            "ListObjectsV2 delimiter");
        Assert.Contains("docs/", byDelimiter.CommonPrefixes ?? []);
        Assert.Contains(byDelimiter.S3Objects ?? [], item => item.Key == "root.txt");

        var firstPage = await CallAsync(
            () => s3.ListObjectsV2Async(
                new ListObjectsV2Request { BucketName = Bucket, MaxKeys = 1 }),
            "ListObjectsV2 page 1");
        Assert.True(firstPage.IsTruncated == true, "A MaxKeys=1 listing over three keys must be truncated.");
        Assert.False(
            string.IsNullOrEmpty(firstPage.NextContinuationToken),
            "No continuation token was returned.");

        var seen = new List<string>();
        string? token = firstPage.NextContinuationToken;
        while (token is not null)
        {
            var page = await CallAsync(
                () => s3.ListObjectsV2Async(
                    new ListObjectsV2Request
                    {
                        BucketName = Bucket,
                        MaxKeys = 1,
                        ContinuationToken = token,
                    }),
                "ListObjectsV2 paged");
            seen.AddRange((page.S3Objects ?? []).Select(item => item.Key));
            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        }

        Assert.Equal(2, seen.Count);
        Assert.Equal(seen.Distinct(StringComparer.Ordinal).Count(), seen.Count);

        var deleted = await CallAsync(
            () => s3.DeleteObjectsAsync(
                new DeleteObjectsRequest
                {
                    BucketName = Bucket,
                    Objects =
                    [
                        new KeyVersion { Key = "docs/report.bin" },
                        new KeyVersion { Key = "docs/extra.bin" },
                    ],
                }),
            "DeleteObjects");
        Assert.Equal(2, (deleted.DeletedObjects ?? []).Count);

        await CallAsync(
            () => s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = "root.txt" }),
            "DeleteObject");

        var missing = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = "root.txt" }));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("NoSuchKey", missing.ErrorCode);

        var empty = await CallAsync(
            () => s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket }),
            "ListObjectsV2 after deleting everything");
        Assert.Empty(empty.S3Objects ?? []);
    }

    [Fact]
    public async Task MultipartOperations_CompleteAndAbortThroughTheSdk()
    {
        using var s3 = CreateS3Client();
        await CreateBucketAsync(s3);

        const string key = "multipart/complete.bin";
        var initiate = await CallAsync(
            () => s3.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest { BucketName = Bucket, Key = key }),
            "InitiateMultipartUpload");
        Assert.False(
            string.IsNullOrEmpty(initiate.UploadId),
            "InitiateMultipartUpload returned no upload id.");

        var first = CreatePayload(5 * 1024 * 1024, 21);
        var second = CreatePayload(2048, 22);
        var partOne = await UploadPartAsync(s3, key, initiate.UploadId, 1, first);
        var partTwo = await UploadPartAsync(s3, key, initiate.UploadId, 2, second);

        var parts = await CallAsync(
            () => s3.ListPartsAsync(
                new ListPartsRequest { BucketName = Bucket, Key = key, UploadId = initiate.UploadId }),
            "ListParts");
        Assert.Equal(
            new[] { 1, 2 },
            (parts.Parts ?? []).OrderBy(part => part.PartNumber).Select(part => part.PartNumber ?? 0));

        await CallAsync(
            () => s3.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = key,
                    UploadId = initiate.UploadId,
                    PartETags = [partOne, partTwo],
                }),
            "CompleteMultipartUpload");

        using (var got = await CallAsync(
                   () => s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = key }),
                   "GetObject after CompleteMultipartUpload"))
        {
            using var buffer = new MemoryStream();
            await got.ResponseStream.CopyToAsync(buffer);
            var assembled = buffer.ToArray();
            Assert.Equal(first.Length + second.Length, assembled.Length);
            Assert.Equal(first, assembled[..first.Length]);
            Assert.Equal(second, assembled[first.Length..]);
        }

        const string abortedKey = "multipart/aborted.bin";
        var pending = await CallAsync(
            () => s3.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest { BucketName = Bucket, Key = abortedKey }),
            "InitiateMultipartUpload (to abort)");
        await UploadPartAsync(s3, abortedKey, pending.UploadId, 1, CreatePayload(5 * 1024 * 1024, 23));

        var uploads = await CallAsync(
            () => s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Bucket }),
            "ListMultipartUploads");
        Assert.Contains(uploads.MultipartUploads ?? [], upload => upload.UploadId == pending.UploadId);

        await CallAsync(
            () => s3.AbortMultipartUploadAsync(
                new AbortMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = abortedKey,
                    UploadId = pending.UploadId,
                }),
            "AbortMultipartUpload");

        var afterAbort = await CallAsync(
            () => s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Bucket }),
            "ListMultipartUploads after AbortMultipartUpload");
        Assert.DoesNotContain(
            afterAbort.MultipartUploads ?? [],
            upload => upload.UploadId == pending.UploadId);

        var abortedGet = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = abortedKey }));
        Assert.Equal("NoSuchKey", abortedGet.ErrorCode);
    }

    [Fact]
    public async Task PresignedUrls_GeneratedByTheSdk_ServePutAndGet()
    {
        using var s3 = CreateS3Client();
        await CreateBucketAsync(s3);

        const string key = "presigned/hello.txt";
        var payload = "console-style direct transfer"u8.ToArray();

        var putUrl = s3.GetPreSignedURL(
            new GetPreSignedUrlRequest
            {
                BucketName = Bucket,
                Key = key,
                Verb = HttpVerb.PUT,
                Protocol = Amazon.S3.Protocol.HTTP,
                Expires = DateTime.UtcNow.AddMinutes(5),
            });

        Assert.StartsWith("http://", putUrl, StringComparison.Ordinal);

        using var http = new HttpClient();
        using (var put = await http.PutAsync(putUrl, new ByteArrayContent(payload)))
        {
            Assert.True(
                put.IsSuccessStatusCode,
                $"Presigned PUT failed with {(int)put.StatusCode}: {await put.Content.ReadAsStringAsync()}");
        }

        var getUrl = s3.GetPreSignedURL(
            new GetPreSignedUrlRequest
            {
                BucketName = Bucket,
                Key = key,
                Verb = HttpVerb.GET,
                Protocol = Amazon.S3.Protocol.HTTP,
                Expires = DateTime.UtcNow.AddMinutes(5),
            });

        using (var get = await http.GetAsync(getUrl))
        {
            Assert.True(
                get.IsSuccessStatusCode,
                $"Presigned GET failed with {(int)get.StatusCode}: {await get.Content.ReadAsStringAsync()}");
            Assert.Equal(payload, await get.Content.ReadAsByteArrayAsync());
        }

        // A tampered signature must be refused, or the URL is not a credential.
        // Flip one nibble in place so the signature keeps its length and stays
        // hex; a length change would be rejected as a malformed parameter
        // instead of as a bad signature.
        var signatureAt = putUrl.IndexOf("X-Amz-Signature=", StringComparison.Ordinal)
            + "X-Amz-Signature=".Length;
        var tampered = string.Concat(
            putUrl.AsSpan(0, signatureAt),
            putUrl[signatureAt] == '0' ? "1" : "0",
            putUrl.AsSpan(signatureAt + 1));
        using (var refused = await http.PutAsync(tampered, new ByteArrayContent(payload)))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
    }

    [Fact]
    public async Task StsSessions_ScopeTemporaryCredentialsAndRefuseChaining()
    {
        using var s3 = CreateS3Client();
        await CreateBucketAsync(s3);

        // A root key may not mint an unscoped session: that would be root by
        // another name, so the server demands a session policy.
        using var sts = CreateStsClient();
        var unscoped = await Assert.ThrowsAnyAsync<AmazonSecurityTokenServiceException>(
            () => sts.AssumeRoleAsync(
                new AssumeRoleRequest
                {
                    RoleArn = "arn:aws:iam::000000000000:role/compat",
                    RoleSessionName = "unscoped",
                    DurationSeconds = 900,
                }));
        Assert.Equal(HttpStatusCode.Forbidden, unscoped.StatusCode);
        Assert.Equal("AccessDenied", unscoped.ErrorCode);

        var scoped = await CallAsync(
            () => sts.AssumeRoleAsync(
                new AssumeRoleRequest
                {
                    RoleArn = "arn:aws:iam::000000000000:role/compat",
                    RoleSessionName = "scoped",
                    DurationSeconds = 900,
                    Policy = """
                        {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":["s3:PutObject","s3:GetObject"],"Resource":"arn:aws:s3:::compat-bucket/scoped/*"}]}
                        """,
                }),
            "sts:AssumeRole");
        Assert.StartsWith("ASIA", scoped.Credentials.AccessKeyId, StringComparison.Ordinal);
        Assert.False(
            string.IsNullOrEmpty(scoped.Credentials.SessionToken),
            "AssumeRole returned no session token.");
        Assert.True(
            scoped.Credentials.Expiration > DateTime.UtcNow,
            "AssumeRole returned credentials that are already expired.");

        using (var session = CreateS3Client(scoped.Credentials))
        {
            var payload = CreatePayload(1024, 31);
            using (var body = new MemoryStream(payload, writable: false))
            {
                await CallAsync(
                    () => session.PutObjectAsync(
                        new PutObjectRequest
                        {
                            BucketName = Bucket,
                            Key = "scoped/inside.bin",
                            InputStream = body,
                        }),
                    "PutObject inside the session policy");
            }

            using (var got = await CallAsync(
                       () => session.GetObjectAsync(
                           new GetObjectRequest { BucketName = Bucket, Key = "scoped/inside.bin" }),
                       "GetObject inside the session policy"))
            {
                using var buffer = new MemoryStream();
                await got.ResponseStream.CopyToAsync(buffer);
                Assert.Equal(payload, buffer.ToArray());
            }

            var outsidePut = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
                () => session.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = "outside/denied.bin",
                        ContentBody = "nope",
                    }));
            Assert.Equal(HttpStatusCode.Forbidden, outsidePut.StatusCode);
            Assert.Equal("AccessDenied", outsidePut.ErrorCode);
        }

        // GetSessionToken is the deliberate unscoped path for the caller's own
        // identity, which is how DJI-style clients ask for temporary credentials.
        var token = await CallAsync(
            () => sts.GetSessionTokenAsync(new GetSessionTokenRequest { DurationSeconds = 900 }),
            "sts:GetSessionToken");
        using (var session = CreateS3Client(token.Credentials))
        {
            await CallAsync(
                () => session.PutObjectAsync(
                    new PutObjectRequest
                    {
                        BucketName = Bucket,
                        Key = "outside/session-token.bin",
                        ContentBody = "unscoped session",
                    }),
                "PutObject with a GetSessionToken session");

            var listed = await CallAsync(
                () => session.ListObjectsV2Async(
                    new ListObjectsV2Request { BucketName = Bucket, Prefix = "outside/" }),
                "ListObjectsV2 with a GetSessionToken session");
            Assert.Single(listed.S3Objects ?? []);
        }

        // `aws sts get-caller-identity` is the standard connectivity probe, and it
        // has to answer for a session credential as well as for the root key.
        var rootIdentity = await CallAsync(
            () => sts.GetCallerIdentityAsync(new GetCallerIdentityRequest()),
            "sts:GetCallerIdentity");
        Assert.Equal(RootAccessKeyId, rootIdentity.UserId);
        Assert.Equal("000000000000", rootIdentity.Account);

        using var chained = CreateStsClient(token.Credentials);
        var sessionIdentity = await CallAsync(
            () => chained.GetCallerIdentityAsync(new GetCallerIdentityRequest()),
            "sts:GetCallerIdentity with a session");
        Assert.StartsWith("arn:aws:sts::", sessionIdentity.Arn, StringComparison.Ordinal);

        // Temporary credentials may not chain another session.
        var refused = await Assert.ThrowsAnyAsync<AmazonSecurityTokenServiceException>(
            () => chained.AssumeRoleAsync(
                new AssumeRoleRequest
                {
                    RoleArn = "arn:aws:iam::000000000000:role/compat",
                    RoleSessionName = "chained",
                    DurationSeconds = 900,
                    Policy = """
                        {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":["s3:GetObject"],"Resource":"arn:aws:s3:::compat-bucket/*"}]}
                        """,
                }));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("AccessDenied", refused.ErrorCode);
    }

    /// <summary>
    /// A bucket policy is the only way to let a browser or an unauthenticated
    /// client read an object. The policy must round-trip through the SDK and the
    /// read must survive a real anonymous client.
    /// </summary>
    [Fact]
    public async Task PublicBucketPolicy_OpensReadToAnAnonymousSdkClient()
    {
        using var s3 = CreateS3Client();
        await CreateBucketAsync(s3);

        var payload = CreatePayload(4096, 77);
        using (var body = new MemoryStream(payload, writable: false))
        {
            await CallAsync(
                () => s3.PutObjectAsync(
                    new PutObjectRequest { BucketName = Bucket, Key = "public.bin", InputStream = body }),
                "PutObject");
        }

        var document = $$"""
            {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::{{Bucket}}/*"}]}
            """;

        await CallAsync(
            () => s3.PutBucketPolicyAsync(
                new PutBucketPolicyRequest { BucketName = Bucket, Policy = document }),
            "PutBucketPolicy");

        var stored = await CallAsync(
            () => s3.GetBucketPolicyAsync(new GetBucketPolicyRequest { BucketName = Bucket }),
            "GetBucketPolicy");
        Assert.Equal(document, stored.Policy);

        using var anonymous = new AmazonS3Client(new AnonymousAWSCredentials(), CreateS3Config());
        using (var response = await CallAsync(
            () => anonymous.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = "public.bin" }),
            "anonymous GetObject"))
        {
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer);
            Assert.Equal(payload, buffer.ToArray());
        }

        await CallAsync(
            () => s3.DeleteBucketPolicyAsync(new DeleteBucketPolicyRequest { BucketName = Bucket }),
            "DeleteBucketPolicy");

        var refused = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => anonymous.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = "public.bin" }));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("AccessDenied", refused.ErrorCode);
    }

    /// <summary>
    /// Subresources this server does not implement must answer
    /// <c>NotImplemented</c>; a caller mapping S3 onto a filesystem should be
    /// told "no" rather than receive an empty document it reads as truth.
    /// </summary>
    [Fact]
    public async Task UnsupportedSurface_FailsFastWithNotImplemented()
    {
        using var s3 = CreateS3Client();
        await CreateBucketAsync(s3);

        using (var body = new MemoryStream(CreatePayload(16, 41), writable: false))
        {
            await CallAsync(
                () => s3.PutObjectAsync(
                    new PutObjectRequest { BucketName = Bucket, Key = "source.bin", InputStream = body }),
                "PutObject before the unsupported calls");
        }

        var versioning = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => s3.PutBucketVersioningAsync(
                new PutBucketVersioningRequest
                {
                    BucketName = Bucket,
                    VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
                }));
        Assert.Equal(HttpStatusCode.NotImplemented, versioning.StatusCode);
        Assert.Equal("NotImplemented", versioning.ErrorCode);

        var acl = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => s3.GetBucketAclAsync(new GetBucketAclRequest { BucketName = Bucket }));
        Assert.Equal(HttpStatusCode.NotImplemented, acl.StatusCode);

        // CopyObject is the server-side move behind `mc mirror`, `s3cmd cp` and
        // `aws s3 cp s3://a s3://b`; it must work without a client round trip.
        var copy = await CallAsync(
            () => s3.CopyObjectAsync(
                new CopyObjectRequest
                {
                    SourceBucket = Bucket,
                    SourceKey = "source.bin",
                    DestinationBucket = Bucket,
                    DestinationKey = "copy.bin",
                }),
            "CopyObject");
        Assert.False(string.IsNullOrEmpty(copy.ETag));

        using (var copied = await CallAsync(
                   () => s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = "copy.bin" }),
                   "GetObject of the copy"))
        {
            using var buffer = new MemoryStream();
            await copied.ResponseStream.CopyToAsync(buffer);
            Assert.Equal(CreatePayload(16, 41), buffer.ToArray());
        }

        // ListObjects (v1) predates ListObjectsV2 but is still the default in
        // older SDKs and in s3cmd.
        var v1 = await CallAsync(
            () => s3.ListObjectsAsync(new ListObjectsRequest { BucketName = Bucket }),
            "ListObjects v1");
        Assert.Contains(v1.S3Objects ?? [], item => item.Key == "copy.bin");

        // Versioning is off, so a probe gets the current keys as "null"
        // versions instead of an error.
        var versions = await CallAsync(
            () => s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket }),
            "ListObjectVersions");
        Assert.Contains(
            versions.Versions ?? [],
            item => item.Key == "copy.bin" && item.VersionId == "null");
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

    private AmazonSecurityTokenServiceClient CreateStsClient()
        => new(new BasicAWSCredentials(RootAccessKeyId, RootSecretKey), CreateStsConfig());

    private AmazonSecurityTokenServiceClient CreateStsClient(Credentials credentials)
        => new(
            new SessionAWSCredentials(
                credentials.AccessKeyId,
                credentials.SecretAccessKey,
                credentials.SessionToken),
            CreateStsConfig());

    private AmazonS3Config CreateS3Config()
    {
        var config = new AmazonS3Config
        {
            ServiceURL = _baseUrl,
            ForcePathStyle = true,
            UseHttp = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
            Timeout = TimeSpan.FromMinutes(5),
        };

        // The checksum suite owns SDK-side checksum behaviour; here the client
        // should look like a plain S3 client that sends no checksum trailers.
        config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
        config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        return config;
    }

    private AmazonSecurityTokenServiceConfig CreateStsConfig()
        => new()
        {
            ServiceURL = _baseUrl,
            UseHttp = true,
            AuthenticationRegion = Region,
            MaxErrorRetry = 0,
            Timeout = TimeSpan.FromMinutes(2),
        };

    private async Task CreateBucketAsync(AmazonS3Client s3)
        => await CallAsync(
            () => s3.PutBucketAsync(new PutBucketRequest { BucketName = Bucket }),
            "CreateBucket");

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
                $"{operation} failed: {exception.ErrorCode} ({(int)exception.StatusCode} {exception.StatusCode})",
                exception);
        }
    }

    private static byte[] CreatePayload(int length, int seed)
    {
        var random = new Random(seed);
        var payload = new byte[length];
        random.NextBytes(payload);
        return payload;
    }
}
