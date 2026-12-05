using S3Sharp.Protocol.S3.Routing;
using Xunit;

namespace S3Sharp.Tests.S3Routing;

public sealed class S3AddressResolverTests
{
    [Fact]
    public void ServiceRootAndAliasResolveToServiceAddress()
    {
        var options = Addressing(alias: "/s3");

        Assert.Equal(new S3ServiceAddress(), Resolve("api.example.com", "/", options));
        Assert.Equal(new S3ServiceAddress(), Resolve("api.example.com", "/s3", options));
        Assert.Equal(new S3ServiceAddress(), Resolve("api.example.com", "/s3/", options));
        Assert.Equal(new S3ServiceAddress(), Resolve("api.example.com", "////", options));
    }

    [Fact]
    public void PathStyleResolvesBucketAndObject()
    {
        var options = Addressing();

        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/photos", options));
        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/photos/", options));
        Assert.Equal(
            new S3ObjectAddress("photos", "2024/cat.jpg", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/photos/2024/cat.jpg", options));
    }

    [Fact]
    public void PathStyleDecodesPercentEscapesExactlyOnce()
    {
        var options = Addressing();

        Assert.Equal(
            new S3ObjectAddress("photos", "café menu.txt", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/photos/caf%C3%A9%20menu.txt", options));
        Assert.Equal(
            new S3ObjectAddress("photos", "%20", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/photos/%2520", options));
        Assert.Equal(
            new S3ObjectAddress("photos", "a/b", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/photos/a%2Fb", options));
    }

    [Fact]
    public void VirtualHostedStyleResolvesBucketAndObject()
    {
        var options = Addressing();

        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: true),
            Resolve("photos.example.com", "/", options));
        Assert.Equal(
            new S3ObjectAddress("photos", "cat.jpg", IsVirtualHostedStyle: true),
            Resolve("photos.example.com", "/cat.jpg", options));
        Assert.Equal(
            new S3ObjectAddress("photos", "a/b", IsVirtualHostedStyle: true),
            Resolve("photos.example.com", "/a/b", options));
    }

    [Fact]
    public void VirtualHostIsCaseInsensitiveAndIgnoresPort()
    {
        var options = Addressing();

        Assert.Equal(
            new S3ObjectAddress("photos", "cat.jpg", IsVirtualHostedStyle: true),
            Resolve("PHOTOS.EXAMPLE.COM:9443", "/cat.jpg", options));
    }

    [Fact]
    public void ServiceHostIsNeverMistakenForAVirtualBucket()
    {
        var options = Addressing();

        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/photos", options));
    }

    [Fact]
    public void ForcePathStyleDisablesVirtualHostResolution()
    {
        var options = Addressing(forcePathStyle: true);

        Assert.Equal(
            new S3ObjectAddress("photos", "cat.jpg", IsVirtualHostedStyle: false),
            Resolve("photos.example.com", "/photos/cat.jpg", options));
    }

    [Fact]
    public void LocalhostAndLoopbackAreNeverVirtualHosts()
    {
        var options = new S3AddressingOptions
        {
            ServiceHost = "api.example.com",
            DomainSuffix = "localhost",
        };

        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: false),
            Resolve("localhost:5000", "/photos", options));
        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: false),
            Resolve("127.0.0.1:5000", "/photos", options));
        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: false),
            Resolve("[::1]:5000", "/photos", options));

        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: true),
            Resolve("photos.localhost", "/", options));
    }

    [Fact]
    public void AliasIsSegmentAwareAndCaseInsensitive()
    {
        var options = Addressing(alias: "/s3");

        Assert.Equal(
            new S3ObjectAddress("photos", "cat.jpg", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/s3/photos/cat.jpg", options));
        Assert.Equal(
            new S3ObjectAddress("photos", "cat.jpg", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/S3/photos/cat.jpg", options));
        Assert.Equal(
            new S3ObjectAddress("s3admin", "photos", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/s3admin/photos", options));
    }

    [Fact]
    public void DisabledAliasKeepsThePathUnchanged()
    {
        var options = Addressing();

        Assert.Equal(
            new S3ObjectAddress("s3", "photos", IsVirtualHostedStyle: false),
            Resolve("api.example.com", "/s3/photos", options));
    }

    [Fact]
    public void MalformedTargetsAreRejectedWithoutThrowing()
    {
        var options = Addressing();

        Assert.False(S3AddressResolver.TryResolve("api.example.com", "photos", options, out _));
        Assert.False(S3AddressResolver.TryResolve("api.example.com", "/photos/%", options, out _));
        Assert.False(S3AddressResolver.TryResolve("api.example.com", "/photos/%2", options, out _));
        Assert.False(S3AddressResolver.TryResolve("api.example.com", "/photos/%ZZ", options, out _));
        Assert.False(S3AddressResolver.TryResolve("api.example.com", "/photos/%FF", options, out _));
        Assert.False(S3AddressResolver.TryResolve("api.example.com", "/photos/\uD800", options, out _));
    }

    [Fact]
    public void EmptySuffixNeverFallsBackToVirtualHosting()
    {
        var options = new S3AddressingOptions { ServiceHost = "api.example.com" };

        Assert.Equal(
            new S3BucketAddress("photos", IsVirtualHostedStyle: false),
            Resolve("photos.example.com", "/photos", options));
    }

    private static S3Address Resolve(string host, string path, S3AddressingOptions options)
    {
        Assert.True(
            S3AddressResolver.TryResolve(host, path, options, out var address),
            $"Expected {host} {path} to resolve.");
        return address!;
    }

    private static S3AddressingOptions Addressing(bool forcePathStyle = false, string? alias = null) => new()
    {
        ServiceHost = "api.example.com",
        DomainSuffix = "example.com",
        AliasPrefix = alias,
        ForcePathStyle = forcePathStyle,
    };
}

public sealed class S3OperationClassifierTests
{
    private static readonly S3Address Bucket = new S3BucketAddress("photos", IsVirtualHostedStyle: false);
    private static readonly S3Address Object = new S3ObjectAddress("photos", "cat.jpg", IsVirtualHostedStyle: false);

    [Fact]
    public void ServiceAddressOnlyAllowsListBuckets()
    {
        Assert.IsType<ListBucketsOperation>(
            S3OperationClassifier.Classify(new S3ServiceAddress(), "GET", Query()));
        Assert.IsType<UnsupportedServiceOperation>(
            S3OperationClassifier.Classify(new S3ServiceAddress(), "POST", Query()));
    }

    [Fact]
    public void BucketMethodMatrix()
    {
        Assert.Equal(
            new CreateBucketOperation("photos"),
            S3OperationClassifier.Classify(Bucket, "PUT", Query()));
        Assert.Equal(
            new HeadBucketOperation("photos"),
            S3OperationClassifier.Classify(Bucket, "HEAD", Query()));
        Assert.Equal(
            new DeleteBucketOperation("photos"),
            S3OperationClassifier.Classify(Bucket, "DELETE", Query()));
        Assert.Equal(
            new UnsupportedBucketOperation("photos", Subresource: null),
            S3OperationClassifier.Classify(Bucket, "PATCH", Query()));
    }

    [Fact]
    public void ListObjectsDistinguishesV1AndV2()
    {
        Assert.Equal(
            new ListObjectsOperation("photos", IsV2: false),
            S3OperationClassifier.Classify(Bucket, "GET", Query()));
        Assert.Equal(
            new ListObjectsOperation("photos", IsV2: true),
            S3OperationClassifier.Classify(Bucket, "GET", Query(("list-type", "2"))));
        Assert.Equal(
            new ListObjectsOperation("photos", IsV2: false),
            S3OperationClassifier.Classify(Bucket, "GET", Query(("list-type", "1"))));
        Assert.Equal(
            new ListObjectsOperation("photos", IsV2: false),
            S3OperationClassifier.Classify(
                Bucket,
                "GET",
                Query(("prefix", "a/"), ("delimiter", "/"), ("max-keys", "10"))));
    }

    [Fact]
    public void BucketSubresourcesAreRecognizedBeforeTheMethod()
    {
        Assert.Equal(
            new GetBucketLocationOperation("photos"),
            S3OperationClassifier.Classify(Bucket, "GET", Query(("location", null))));
        Assert.Equal(
            new ListObjectVersionsOperation("photos"),
            S3OperationClassifier.Classify(Bucket, "GET", Query(("versions", null))));
        Assert.Equal(
            new DeleteObjectsOperation("photos"),
            S3OperationClassifier.Classify(Bucket, "POST", Query(("delete", null))));
    }

    [Fact]
    public void UnsupportedBucketSubresourcesCarryTheirName()
    {
        Assert.Equal(
            new UnsupportedBucketOperation("photos", "acl"),
            S3OperationClassifier.Classify(Bucket, "PUT", Query(("acl", null))));
        Assert.Equal(
            new ListMultipartUploadsOperation("photos"),
            S3OperationClassifier.Classify(Bucket, "GET", Query(("uploads", null))));
        Assert.Equal(
            new UnsupportedBucketOperation("photos", "delete"),
            S3OperationClassifier.Classify(Bucket, "GET", Query(("delete", null))));
    }

    [Fact]
    public void CorsPreflightIsClassifiedForBucketsAndObjects()
    {
        Assert.Equal(
            new S3CorsPreflightOperation("photos"),
            S3OperationClassifier.Classify(Bucket, "OPTIONS", Query()));
        Assert.Equal(
            new S3CorsPreflightOperation("photos"),
            S3OperationClassifier.Classify(Object, "OPTIONS", Query(("acl", null))));
    }

    [Fact]
    public void ObjectMethodMatrix()
    {
        Assert.Equal(
            new GetObjectOperation("photos", "cat.jpg"),
            S3OperationClassifier.Classify(Object, "GET", Query()));
        Assert.Equal(
            new HeadObjectOperation("photos", "cat.jpg"),
            S3OperationClassifier.Classify(Object, "HEAD", Query()));
        Assert.Equal(
            new PutObjectOperation("photos", "cat.jpg"),
            S3OperationClassifier.Classify(Object, "PUT", Query()));
        Assert.Equal(
            new DeleteObjectOperation("photos", "cat.jpg"),
            S3OperationClassifier.Classify(Object, "DELETE", Query()));
        Assert.Equal(
            new UnsupportedObjectOperation("photos", "cat.jpg", Subresource: null),
            S3OperationClassifier.Classify(Object, "PATCH", Query()));
    }

    [Fact]
    public void CopySourceTurnsPutIntoCopyObject()
    {
        Assert.Equal(
            new CopyObjectOperation("photos", "cat.jpg"),
            S3OperationClassifier.Classify(Object, "PUT", Query(), hasCopySource: true));
    }

    [Fact]
    public void ObjectSubresourcesWinOverTheMethod()
    {
        Assert.Equal(
            new UnsupportedObjectOperation("photos", "cat.jpg", "tagging"),
            S3OperationClassifier.Classify(Object, "GET", Query(("tagging", null))));
        Assert.Equal(
            new UnsupportedObjectOperation("photos", "cat.jpg", "retention"),
            S3OperationClassifier.Classify(Object, "PUT", Query(("retention", null)), hasCopySource: true));
        Assert.Equal(
            new CreateMultipartUploadOperation("photos", "cat.jpg"),
            S3OperationClassifier.Classify(Object, "POST", Query(("uploads", null))));
        Assert.Equal(
            new UploadPartOperation("photos", "cat.jpg", "abc", 1),
            S3OperationClassifier.Classify(Object, "PUT", Query(("uploadId", "abc"), ("partNumber", "1"))));
    }

    [Fact]
    public void MultipartUploadIdSelectsTheOperation()
    {
        Assert.Equal(
            new CompleteMultipartUploadOperation("photos", "cat.jpg", "abc"),
            S3OperationClassifier.Classify(Object, "POST", Query(("uploadId", "abc"))));
        Assert.Equal(
            new AbortMultipartUploadOperation("photos", "cat.jpg", "abc"),
            S3OperationClassifier.Classify(Object, "DELETE", Query(("uploadId", "abc"))));
        Assert.Equal(
            new ListPartsOperation("photos", "cat.jpg", "abc"),
            S3OperationClassifier.Classify(Object, "GET", Query(("uploadId", "abc"))));
    }

    [Fact]
    public void MalformedMultipartParametersStayUnsupported()
    {
        Assert.Equal(
            new UnsupportedObjectOperation("photos", "cat.jpg", "uploadId"),
            S3OperationClassifier.Classify(Object, "PUT", Query(("uploadId", null))));
        Assert.Equal(
            new UnsupportedObjectOperation("photos", "cat.jpg", "partNumber"),
            S3OperationClassifier.Classify(
                Object,
                "PUT",
                Query(("uploadId", "abc"), ("partNumber", "first"))));
        Assert.Equal(
            new UnsupportedObjectOperation("photos", "cat.jpg", "partNumber"),
            S3OperationClassifier.Classify(
                Object,
                "GET",
                Query(("uploadId", "abc"), ("partNumber", "1"))));
    }

    [Fact]
    public void UnrelatedQueryKeysDoNotChangeTheOperation()
    {
        Assert.Equal(
            new GetObjectOperation("photos", "cat.jpg"),
            S3OperationClassifier.Classify(
                Object,
                "GET",
                Query(
                    ("X-Amz-Signature", "deadbeef"),
                    ("response-content-type", "text/plain"),
                    ("versionId", "v1"))));
    }

    [Fact]
    public void EveryAddressAndMethodCombinationProducesAnOperation()
    {
        string[] methods = ["GET", "PUT", "POST", "DELETE", "HEAD", "OPTIONS", "PATCH", "TRACE"];
        S3Address[] addresses =
        [
            new S3ServiceAddress(),
            Bucket,
            Object,
        ];

        foreach (var address in addresses)
        {
            foreach (var method in methods)
            {
                Assert.NotNull(S3OperationClassifier.Classify(address, method, Query()));
            }
        }
    }

    private static IReadOnlyDictionary<string, string?> Query(params (string Key, string? Value)[] pairs)
    {
        var query = new Dictionary<string, string?>(pairs.Length, StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            query[key] = value;
        }

        return query;
    }
}
