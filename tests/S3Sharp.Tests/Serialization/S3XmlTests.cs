using System.Xml.Linq;
using S3Sharp.Protocol.S3.Serialization;
using S3Sharp.Protocol.S3.Validation;
using Xunit;

namespace S3Sharp.Tests.Serialization;

public sealed class S3XmlTests
{
    private static readonly DateTimeOffset Timestamp = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly XNamespace Ns = S3Xml.Namespace;

    [Fact]
    public void ListBuckets_RendersOwnerBucketsAndNamespace()
    {
        var xml = S3Xml.ListBuckets(new S3ListBucketsResult(
            new[] { new S3BucketInfo("alpha", Timestamp) },
            new S3Owner("owner-id", "owner-name")));

        var root = XDocument.Parse(xml).Root!;

        Assert.Equal("ListAllMyBucketsResult", root.Name.LocalName);
        Assert.Equal(Ns, root.Name.Namespace);
        Assert.Equal("owner-id", root.Element(Ns + "Owner")!.Element(Ns + "ID")!.Value);
        Assert.Equal("owner-name", root.Element(Ns + "Owner")!.Element(Ns + "DisplayName")!.Value);
        Assert.Equal("alpha", root.Element(Ns + "Buckets")!.Element(Ns + "Bucket")!.Element(Ns + "Name")!.Value);
        Assert.Equal(
            "2024-01-02T03:04:05.000Z",
            root.Element(Ns + "Buckets")!.Element(Ns + "Bucket")!.Element(Ns + "CreationDate")!.Value);
    }

    [Fact]
    public void ListObjectsV2_RendersAllFieldsInS3Order()
    {
        var xml = S3Xml.ListObjectsV2(new S3ListObjectsV2Result(
            "photos",
            new[]
            {
                new S3ObjectInfo("a.txt", Timestamp, "abc", 12),
                new S3ObjectInfo("b/c.txt", Timestamp, "\"def\"", 34),
            },
            new[] { "b/" },
            Prefix: string.Empty,
            Delimiter: "/",
            MaxKeys: 2,
            IsTruncated: true,
            ContinuationToken: "token",
            NextContinuationToken: "next"));

        var root = XDocument.Parse(xml).Root!;

        Assert.Equal(
            new[]
            {
                "Name",
                "Prefix",
                "KeyCount",
                "MaxKeys",
                "Delimiter",
                "IsTruncated",
                "Contents",
                "Contents",
                "CommonPrefixes",
                "ContinuationToken",
                "NextContinuationToken",
            },
            root.Elements().Select(element => element.Name.LocalName));

        Assert.Equal("3", root.Element(Ns + "KeyCount")!.Value);
        Assert.Equal("true", root.Element(Ns + "IsTruncated")!.Value);
        Assert.Equal("next", root.Element(Ns + "NextContinuationToken")!.Value);

        var contents = root.Elements(Ns + "Contents").ToArray();
        Assert.Equal("\"abc\"", contents[0].Element(Ns + "ETag")!.Value);
        Assert.Equal("\"def\"", contents[1].Element(Ns + "ETag")!.Value);
        Assert.Equal("12", contents[0].Element(Ns + "Size")!.Value);
        Assert.Equal("STANDARD", contents[0].Element(Ns + "StorageClass")!.Value);
    }

    [Fact]
    public void ListObjectsV2_EscapesKeysAndRoundTrips()
    {
        const string key = "a & <b> \"c\"";
        var xml = S3Xml.ListObjectsV2(new S3ListObjectsV2Result(
            "photos",
            new[] { new S3ObjectInfo(key, Timestamp, "abc", 1) },
            Array.Empty<string>()));

        Assert.DoesNotContain("<Key>a & <b>", xml, StringComparison.Ordinal);
        Assert.Equal(
            key,
            XDocument.Parse(xml).Root!.Element(Ns + "Contents")!.Element(Ns + "Key")!.Value);
    }

    [Fact]
    public void ListObjectsV1_RendersMarkerAndNextMarkerWithoutAKeyCount()
    {
        var xml = S3Xml.ListObjectsV1(new S3ListObjectsV1Result(
            "photos",
            new[] { new S3ObjectInfo("b.txt", Timestamp, "abc", 7) },
            new[] { "c/" },
            Prefix: string.Empty,
            Delimiter: "/",
            Marker: "a.txt",
            NextMarker: "next",
            MaxKeys: 1,
            IsTruncated: true));

        var root = XDocument.Parse(xml).Root!;

        Assert.Equal("ListBucketResult", root.Name.LocalName);
        Assert.Equal(Ns, root.Name.Namespace);
        Assert.Equal("a.txt", root.Element(Ns + "Marker")!.Value);
        Assert.Equal("next", root.Element(Ns + "NextMarker")!.Value);
        Assert.Null(root.Element(Ns + "KeyCount"));
        Assert.Equal("7", root.Element(Ns + "Contents")!.Element(Ns + "Size")!.Value);
        Assert.Equal("c/", root.Element(Ns + "CommonPrefixes")!.Element(Ns + "Prefix")!.Value);
    }

    [Fact]
    public void ListVersions_RendersVersionsAndDeleteMarkers()
    {
        var xml = S3Xml.ListVersions(new S3ListVersionsResult(
            "photos",
            new[]
            {
                new S3ObjectVersionInfo("k", "v1", true, Timestamp, "etag", 5),
                new S3ObjectVersionInfo("k", "v2", false, Timestamp, string.Empty, 0, IsDeleteMarker: true),
            },
            new[] { "folder/" },
            NextKeyMarker: "k",
            NextVersionIdMarker: "v2",
            IsTruncated: true));

        var root = XDocument.Parse(xml).Root!;
        var version = root.Element("Version") ?? root.Element(Ns + "Version");
        var marker = root.Element("DeleteMarker") ?? root.Element(Ns + "DeleteMarker");

        Assert.NotNull(version);
        Assert.NotNull(marker);
        Assert.Equal("v1", version!.Element(Ns + "VersionId")!.Value);
        Assert.Equal("\"etag\"", version.Element(Ns + "ETag")!.Value);
        Assert.Null(marker!.Element(Ns + "Size"));
        Assert.Equal("v2", marker.Element(Ns + "VersionId")!.Value);
        Assert.Equal("v2", root.Element(Ns + "NextVersionIdMarker")!.Value);
    }

    [Fact]
    public void LocationConstraint_OmitsUsEast1AndEmptyRegion()
    {
        var unconstrained = XDocument.Parse(S3Xml.LocationConstraint("us-east-1")).Root!;
        var empty = XDocument.Parse(S3Xml.LocationConstraint(null)).Root!;
        var explicitRegion = XDocument.Parse(S3Xml.LocationConstraint("eu-west-1")).Root!;

        Assert.Equal(string.Empty, unconstrained.Value);
        Assert.Equal(string.Empty, empty.Value);
        Assert.Equal("eu-west-1", explicitRegion.Value);
    }

    [Fact]
    public void DeleteResult_RendersDeletedAndFailedEntries()
    {
        var xml = S3Xml.DeleteResult(new S3DeleteResult(
            new[] { new S3DeletedObject("a"), new S3DeletedObject("b", "v1") },
            new[] { new S3DeleteFailure("c", S3ErrorCodes.AccessDenied, "denied", "v2") }));

        var root = XDocument.Parse(xml).Root!;
        var deleted = root.Elements(Ns + "Deleted").ToArray();
        var error = root.Element(Ns + "Error")!;

        Assert.Equal(2, deleted.Length);
        Assert.Equal("v1", deleted[1].Element(Ns + "VersionId")!.Value);
        Assert.Equal("AccessDenied", error.Element(Ns + "Code")!.Value);
        Assert.Equal("v2", error.Element(Ns + "VersionId")!.Value);
    }

    [Fact]
    public void CopyObjectResult_QuotesETag()
    {
        var root = XDocument.Parse(S3Xml.CopyObjectResult(new S3CopyObjectResult(Timestamp, "abc"))).Root!;

        Assert.Equal("\"abc\"", root.Element(Ns + "ETag")!.Value);
        Assert.Equal("2024-01-02T03:04:05.000Z", root.Element(Ns + "LastModified")!.Value);
    }

    [Fact]
    public void Error_RendersCodeMessageResourceAndRequestId()
    {
        var xml = S3Xml.Error(new S3Error(
            S3ErrorCodes.NoSuchKey,
            "The specified key does not exist.",
            "/photos/a.txt",
            "req-1"));

        var root = XDocument.Parse(xml).Root!;

        Assert.Equal("Error", root.Name.LocalName);
        Assert.Empty(root.Name.NamespaceName);
        Assert.Equal("NoSuchKey", root.Element("Code")!.Value);
        Assert.Equal("/photos/a.txt", root.Element("Resource")!.Value);
        Assert.Equal("req-1", root.Element("RequestId")!.Value);
    }

    [Theory]
    [InlineData(S3ErrorCodes.NoSuchKey, 404)]
    [InlineData(S3ErrorCodes.NoSuchBucket, 404)]
    [InlineData(S3ErrorCodes.AccessDenied, 403)]
    [InlineData(S3ErrorCodes.SignatureDoesNotMatch, 403)]
    [InlineData(S3ErrorCodes.BucketAlreadyExists, 409)]
    [InlineData(S3ErrorCodes.BucketNotEmpty, 409)]
    [InlineData(S3ErrorCodes.PreconditionFailed, 412)]
    [InlineData(S3ErrorCodes.InvalidRange, 416)]
    [InlineData(S3ErrorCodes.InternalError, 500)]
    [InlineData(S3ErrorCodes.NotImplemented, 501)]
    [InlineData(S3ErrorCodes.SlowDown, 503)]
    [InlineData("SomethingNew", 400)]
    public void ErrorCodes_MapToHttpStatus(string code, int expected)
    {
        Assert.Equal(expected, S3ErrorCodes.GetStatusCode(code));
        Assert.Equal(expected, new S3Error(code, "message").StatusCode);
    }

    [Fact]
    public void DeleteRequest_ParsesObjectsVersionIdsAndQuiet()
    {
        const string xml =
            "<Delete xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">" +
            "<Object><Key>a</Key></Object>" +
            "<Object><Key>b</Key><VersionId>v1</VersionId></Object>" +
            "<Quiet>true</Quiet>" +
            "</Delete>";

        Assert.True(S3Xml.TryParseDeleteRequest(xml, out var request));
        Assert.NotNull(request);
        Assert.True(request!.Quiet);
        Assert.Equal(2, request.Objects.Count);
        Assert.Null(request.Objects[0].VersionId);
        Assert.Equal("v1", request.Objects[1].VersionId);
    }

    [Fact]
    public void DeleteRequest_RejectsMalformedOrDangerousXml()
    {
        Assert.False(S3Xml.TryParseDeleteRequest(null, out _));
        Assert.False(S3Xml.TryParseDeleteRequest("<NotDelete/>", out _));
        Assert.False(S3Xml.TryParseDeleteRequest("<Delete><Object></Object></Delete>", out _));
        Assert.False(S3Xml.TryParseDeleteRequest("<Delete>", out _));
        Assert.False(S3Xml.TryParseDeleteRequest(
            "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]>" +
            "<Delete><Object><Key>&xxe;</Key></Object></Delete>",
            out _));
    }

    [Fact]
    public void InitiateMultipartUpload_RendersBucketKeyAndUploadId()
    {
        var root = XDocument.Parse(S3Xml.InitiateMultipartUpload(
            new S3CreateMultipartUploadResult("photos", "big.iso", "up-1"))).Root!;

        Assert.Equal("InitiateMultipartUploadResult", root.Name.LocalName);
        Assert.Equal(Ns, root.Name.Namespace);
        Assert.Equal("photos", root.Element(Ns + "Bucket")!.Value);
        Assert.Equal("big.iso", root.Element(Ns + "Key")!.Value);
        Assert.Equal("up-1", root.Element(Ns + "UploadId")!.Value);
    }

    [Fact]
    public void ListParts_RendersPartFieldsOwnerAndChecksumAlgorithm()
    {
        var xml = S3Xml.ListParts(new S3ListPartsResult(
            "photos",
            "big.iso",
            "up-1",
            new[]
            {
                new S3MultipartPart(1, Timestamp, "abc", 5),
                new S3MultipartPart(3, Timestamp, "\"def\"", 7),
            },
            PartNumberMarker: 0,
            NextPartNumberMarker: 3,
            MaxParts: 2,
            IsTruncated: true,
            Owner: new S3Owner("owner-id", "owner-name"),
            ChecksumAlgorithm: "CRC32C"));

        var root = XDocument.Parse(xml).Root!;

        Assert.Equal(
            new[]
            {
                "Bucket",
                "Key",
                "UploadId",
                "PartNumberMarker",
                "NextPartNumberMarker",
                "MaxParts",
                "IsTruncated",
                "Part",
                "Part",
                "Owner",
                "StorageClass",
                "ChecksumAlgorithm",
            },
            root.Elements().Select(element => element.Name.LocalName));

        var part = root.Elements(Ns + "Part").First();
        Assert.Equal("1", part.Element(Ns + "PartNumber")!.Value);
        Assert.Equal("\"abc\"", part.Element(Ns + "ETag")!.Value);
        Assert.Equal("5", part.Element(Ns + "Size")!.Value);
        Assert.Equal(
            "2024-01-02T03:04:05.000Z",
            part.Element(Ns + "LastModified")!.Value);
        Assert.Equal("owner-id", root.Element(Ns + "Owner")!.Element(Ns + "ID")!.Value);
        Assert.Equal("CRC32C", root.Element(Ns + "ChecksumAlgorithm")!.Value);
    }

    [Fact]
    public void ListMultipartUploads_RendersUploadsMarkersAndCommonPrefixes()
    {
        var xml = S3Xml.ListMultipartUploads(new S3ListMultipartUploadsResult(
            "photos",
            new[] { new S3MultipartUploadSummary("a/big.iso", "up-1", Timestamp) },
            new[] { "a/" },
            Prefix: "a/",
            Delimiter: "/",
            KeyMarker: "a",
            UploadIdMarker: "up-0",
            NextKeyMarker: "a/big.iso",
            NextUploadIdMarker: "up-1",
            MaxUploads: 1,
            IsTruncated: true));

        var root = XDocument.Parse(xml).Root!;

        Assert.Equal(
            new[]
            {
                "Bucket",
                "KeyMarker",
                "UploadIdMarker",
                "NextKeyMarker",
                "NextUploadIdMarker",
                "Delimiter",
                "Prefix",
                "MaxUploads",
                "IsTruncated",
                "Upload",
                "CommonPrefixes",
            },
            root.Elements().Select(element => element.Name.LocalName));

        var upload = root.Element(Ns + "Upload")!;
        Assert.Equal("a/big.iso", upload.Element(Ns + "Key")!.Value);
        Assert.Equal("up-1", upload.Element(Ns + "UploadId")!.Value);
        Assert.Equal("STANDARD", upload.Element(Ns + "StorageClass")!.Value);
        Assert.Equal("a/", root.Element(Ns + "CommonPrefixes")!.Element(Ns + "Prefix")!.Value);
        Assert.Equal("true", root.Element(Ns + "IsTruncated")!.Value);
    }

    [Fact]
    public void CompleteMultipartUpload_QuotesETagAndRendersLocation()
    {
        var root = XDocument.Parse(S3Xml.CompleteMultipartUpload(
            new S3CompleteMultipartUploadResult(
                "http://localhost/photos/big.iso",
                "photos",
                "big.iso",
                "abc-2"))).Root!;

        Assert.Equal("CompleteMultipartUploadResult", root.Name.LocalName);
        Assert.Equal("http://localhost/photos/big.iso", root.Element(Ns + "Location")!.Value);
        Assert.Equal("\"abc-2\"", root.Element(Ns + "ETag")!.Value);
    }

    [Fact]
    public void CompleteMultipartUploadRequest_ParsesPartsAndTrimsETag()
    {
        const string xml =
            "<CompleteMultipartUpload xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">" +
            "<Part><PartNumber>1</PartNumber><ETag>\"abc\"</ETag></Part>" +
            "<Part><PartNumber>2</PartNumber><ETag> \"def\" </ETag></Part>" +
            "</CompleteMultipartUpload>";

        Assert.True(S3Xml.TryParseCompleteMultipartUpload(xml, out var request));
        Assert.NotNull(request);
        Assert.Equal(2, request!.Parts.Count);
        Assert.Equal(1, request.Parts[0].PartNumber);
        Assert.Equal("\"abc\"", request.Parts[0].ETag);
        Assert.Equal("\"def\"", request.Parts[1].ETag);
    }

    [Fact]
    public void CompleteMultipartUploadRequest_RejectsMalformedOrDangerousXml()
    {
        Assert.False(S3Xml.TryParseCompleteMultipartUpload(null, out _));
        Assert.False(S3Xml.TryParseCompleteMultipartUpload("<NotComplete/>", out _));
        Assert.False(S3Xml.TryParseCompleteMultipartUpload(
            "<CompleteMultipartUpload><Part><ETag>\"abc\"</ETag></Part></CompleteMultipartUpload>",
            out _));
        Assert.False(S3Xml.TryParseCompleteMultipartUpload(
            "<CompleteMultipartUpload><Part><PartNumber>1</PartNumber></Part></CompleteMultipartUpload>",
            out _));
        Assert.False(S3Xml.TryParseCompleteMultipartUpload(
            "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]>" +
            "<CompleteMultipartUpload><Part><PartNumber>&xxe;</PartNumber><ETag>e</ETag></Part>" +
            "</CompleteMultipartUpload>",
            out _));
    }

    [Theory]
    [InlineData("my-bucket", true)]
    [InlineData("my.bucket.name", true)]
    [InlineData("abc", true)]
    [InlineData("ab", false)]
    [InlineData("My-Bucket", false)]
    [InlineData("-bucket", false)]
    [InlineData("bucket-", false)]
    [InlineData("a..b", false)]
    [InlineData("192.168.5.4", false)]
    [InlineData("xn--bucket", false)]
    [InlineData("a_b", false)]
    public void BucketName_IsValidated(string name, bool expected)
    {
        Assert.Equal(expected, S3NameValidator.IsValidBucketName(name));
    }

    [Fact]
    public void BucketName_EnforcesLengthBounds()
    {
        Assert.True(S3NameValidator.IsValidBucketName(new string('a', 63)));
        Assert.False(S3NameValidator.IsValidBucketName(new string('a', 64)));
        Assert.False(S3NameValidator.IsValidBucketName(new string('a', 2)));
    }

    [Fact]
    public void ObjectKey_EnforcesByteLengthAndRejectsNull()
    {
        Assert.False(S3NameValidator.IsValidObjectKey(null));
        Assert.False(S3NameValidator.IsValidObjectKey(string.Empty));
        Assert.True(S3NameValidator.IsValidObjectKey(new string('a', 1024)));
        Assert.False(S3NameValidator.IsValidObjectKey(new string('a', 1025)));
        Assert.False(S3NameValidator.IsValidObjectKey("a\0b"));
        Assert.False(S3NameValidator.IsValidObjectKey(new string('中', 512)));
    }
}
