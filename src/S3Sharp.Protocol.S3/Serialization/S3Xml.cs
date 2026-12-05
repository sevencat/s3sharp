using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace S3Sharp.Protocol.S3.Serialization;

/// <summary>
/// Writes the S3 XML documents the server returns and reads the few request
/// documents it needs. Element names and ordering follow the S3 REST API.
/// </summary>
public static class S3Xml
{
    /// <summary>The S3 XML namespace (<c>http://s3.amazonaws.com/doc/2006-03-01/</c>).</summary>
    public static readonly XNamespace Namespace = "http://s3.amazonaws.com/doc/2006-03-01/";

    private const string Declaration = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>";
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static string ListBuckets(S3ListBucketsResult result)
    {
        var root = new XElement(Namespace + "ListAllMyBucketsResult");

        if (result.Owner is { } owner)
        {
            root.Add(Owner(owner));
        }

        var buckets = new XElement(Namespace + "Buckets");
        foreach (var bucket in result.Buckets)
        {
            buckets.Add(
                new XElement(
                    Namespace + "Bucket",
                    new XElement(Namespace + "Name", bucket.Name),
                    new XElement(Namespace + "CreationDate", FormatTimestamp(bucket.CreationDate))));
        }

        root.Add(buckets);

        if (result.Prefix is not null)
        {
            root.Add(new XElement(Namespace + "Prefix", result.Prefix));
        }

        if (result.ContinuationToken is not null)
        {
            root.Add(new XElement(Namespace + "ContinuationToken", result.ContinuationToken));
        }

        return Serialize(root);
    }

    public static string ListObjectsV2(S3ListObjectsV2Result result)
    {
        var root = new XElement(
            Namespace + "ListBucketResult",
            new XElement(Namespace + "Name", result.Bucket));

        if (result.Prefix is not null)
        {
            root.Add(new XElement(Namespace + "Prefix", result.Prefix));
        }

        if (result.StartAfter is not null)
        {
            root.Add(new XElement(Namespace + "StartAfter", result.StartAfter));
        }

        root.Add(new XElement(
            Namespace + "KeyCount",
            result.KeyCount ?? result.Objects.Count + result.CommonPrefixes.Count));

        root.Add(new XElement(Namespace + "MaxKeys", result.MaxKeys));

        if (result.Delimiter is not null)
        {
            root.Add(new XElement(Namespace + "Delimiter", result.Delimiter));
        }

        root.Add(new XElement(Namespace + "IsTruncated", result.IsTruncated));

        foreach (var item in result.Objects)
        {
            root.Add(
                new XElement(
                    Namespace + "Contents",
                    new XElement(Namespace + "Key", item.Key),
                    new XElement(Namespace + "LastModified", FormatTimestamp(item.LastModified)),
                    new XElement(Namespace + "ETag", QuoteETag(item.ETag)),
                    new XElement(Namespace + "Size", item.Size),
                    new XElement(Namespace + "StorageClass", item.StorageClass)));
        }

        foreach (var prefix in result.CommonPrefixes)
        {
            root.Add(
                new XElement(
                    Namespace + "CommonPrefixes",
                    new XElement(Namespace + "Prefix", prefix)));
        }

        if (result.ContinuationToken is not null)
        {
            root.Add(new XElement(Namespace + "ContinuationToken", result.ContinuationToken));
        }

        if (result.NextContinuationToken is not null)
        {
            root.Add(new XElement(Namespace + "NextContinuationToken", result.NextContinuationToken));
        }

        return Serialize(root);
    }

    public static string ListObjectsV1(S3ListObjectsV1Result result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var root = new XElement(
            Namespace + "ListBucketResult",
            new XElement(Namespace + "Name", result.Bucket));

        if (result.Prefix is not null)
        {
            root.Add(new XElement(Namespace + "Prefix", result.Prefix));
        }

        if (result.Marker is not null)
        {
            root.Add(new XElement(Namespace + "Marker", result.Marker));
        }

        if (result.NextMarker is not null)
        {
            root.Add(new XElement(Namespace + "NextMarker", result.NextMarker));
        }

        root.Add(new XElement(Namespace + "MaxKeys", result.MaxKeys));

        if (result.Delimiter is not null)
        {
            root.Add(new XElement(Namespace + "Delimiter", result.Delimiter));
        }

        root.Add(new XElement(Namespace + "IsTruncated", result.IsTruncated));

        foreach (var item in result.Objects)
        {
            root.Add(
                new XElement(
                    Namespace + "Contents",
                    new XElement(Namespace + "Key", item.Key),
                    new XElement(Namespace + "LastModified", FormatTimestamp(item.LastModified)),
                    new XElement(Namespace + "ETag", QuoteETag(item.ETag)),
                    new XElement(Namespace + "Size", item.Size),
                    new XElement(Namespace + "StorageClass", item.StorageClass)));
        }

        foreach (var prefix in result.CommonPrefixes)
        {
            root.Add(
                new XElement(
                    Namespace + "CommonPrefixes",
                    new XElement(Namespace + "Prefix", prefix)));
        }

        return Serialize(root);
    }

    public static string ListVersions(S3ListVersionsResult result)
    {
        var root = new XElement(
            Namespace + "ListVersionsResult",
            new XElement(Namespace + "Name", result.Bucket));

        AddOptional(root, "Prefix", result.Prefix);
        AddOptional(root, "KeyMarker", result.KeyMarker);
        AddOptional(root, "VersionIdMarker", result.VersionIdMarker);
        AddOptional(root, "NextKeyMarker", result.NextKeyMarker);
        AddOptional(root, "NextVersionIdMarker", result.NextVersionIdMarker);

        root.Add(new XElement(Namespace + "MaxKeys", result.MaxKeys));
        AddOptional(root, "Delimiter", result.Delimiter);
        root.Add(new XElement(Namespace + "IsTruncated", result.IsTruncated));

        foreach (var version in result.Versions)
        {
            root.Add(VersionEntry(version));
        }

        foreach (var prefix in result.CommonPrefixes)
        {
            root.Add(
                new XElement(
                    Namespace + "CommonPrefixes",
                    new XElement(Namespace + "Prefix", prefix)));
        }

        return Serialize(root);
    }

    /// <summary>Renders <c>GetBucketLocation</c>; <c>us-east-1</c> and empty mean "no constraint".</summary>
    public static string LocationConstraint(string? region)
    {
        var root = new XElement(Namespace + "LocationConstraint");

        if (!string.IsNullOrEmpty(region)
            && !region.Equals("us-east-1", StringComparison.Ordinal))
        {
            root.Value = region;
        }

        return Serialize(root);
    }

    public static string DeleteResult(S3DeleteResult result)
    {
        var root = new XElement(Namespace + "DeleteResult");

        foreach (var deleted in result.Deleted)
        {
            var element = new XElement(
                Namespace + "Deleted",
                new XElement(Namespace + "Key", deleted.Key));

            if (deleted.VersionId is not null)
            {
                element.Add(new XElement(Namespace + "VersionId", deleted.VersionId));
            }

            root.Add(element);
        }

        foreach (var failure in result.Errors)
        {
            var element = new XElement(
                Namespace + "Error",
                new XElement(Namespace + "Key", failure.Key));

            if (failure.VersionId is not null)
            {
                element.Add(new XElement(Namespace + "VersionId", failure.VersionId));
            }

            element.Add(
                new XElement(Namespace + "Code", failure.Code),
                new XElement(Namespace + "Message", failure.Message));

            root.Add(element);
        }

        return Serialize(root);
    }

    public static string CopyObjectResult(S3CopyObjectResult result)
    {
        var root = new XElement(
            Namespace + "CopyObjectResult",
            new XElement(Namespace + "ETag", QuoteETag(result.ETag)),
            new XElement(Namespace + "LastModified", FormatTimestamp(result.LastModified)));

        return Serialize(root);
    }

    public static string InitiateMultipartUpload(S3CreateMultipartUploadResult result)
    {
        var root = new XElement(
            Namespace + "InitiateMultipartUploadResult",
            new XElement(Namespace + "Bucket", result.Bucket),
            new XElement(Namespace + "Key", result.Key),
            new XElement(Namespace + "UploadId", result.UploadId));

        return Serialize(root);
    }

    public static string ListParts(S3ListPartsResult result)
    {
        var root = new XElement(
            Namespace + "ListPartsResult",
            new XElement(Namespace + "Bucket", result.Bucket),
            new XElement(Namespace + "Key", result.Key),
            new XElement(Namespace + "UploadId", result.UploadId),
            new XElement(Namespace + "PartNumberMarker", result.PartNumberMarker),
            new XElement(Namespace + "NextPartNumberMarker", result.NextPartNumberMarker),
            new XElement(Namespace + "MaxParts", result.MaxParts),
            new XElement(Namespace + "IsTruncated", result.IsTruncated));

        foreach (var part in result.Parts)
        {
            root.Add(
                new XElement(
                    Namespace + "Part",
                    new XElement(Namespace + "PartNumber", part.PartNumber),
                    new XElement(Namespace + "LastModified", FormatTimestamp(part.LastModified)),
                    new XElement(Namespace + "ETag", QuoteETag(part.ETag)),
                    new XElement(Namespace + "Size", part.Size)));
        }

        if (result.Owner is { } owner)
        {
            root.Add(Owner(owner));
        }

        root.Add(new XElement(Namespace + "StorageClass", result.StorageClass));

        if (result.ChecksumAlgorithm is not null)
        {
            root.Add(new XElement(Namespace + "ChecksumAlgorithm", result.ChecksumAlgorithm));
        }

        return Serialize(root);
    }

    public static string ListMultipartUploads(S3ListMultipartUploadsResult result)
    {
        var root = new XElement(
            Namespace + "ListMultipartUploadsResult",
            new XElement(Namespace + "Bucket", result.Bucket));

        AddOptional(root, "KeyMarker", result.KeyMarker);
        AddOptional(root, "UploadIdMarker", result.UploadIdMarker);
        AddOptional(root, "NextKeyMarker", result.NextKeyMarker);
        AddOptional(root, "NextUploadIdMarker", result.NextUploadIdMarker);
        AddOptional(root, "Delimiter", result.Delimiter);
        AddOptional(root, "Prefix", result.Prefix);

        root.Add(new XElement(Namespace + "MaxUploads", result.MaxUploads));
        root.Add(new XElement(Namespace + "IsTruncated", result.IsTruncated));

        foreach (var upload in result.Uploads)
        {
            var element = new XElement(
                Namespace + "Upload",
                new XElement(Namespace + "Key", upload.Key),
                new XElement(Namespace + "UploadId", upload.UploadId),
                new XElement(Namespace + "Initiated", FormatTimestamp(upload.Initiated)),
                new XElement(Namespace + "StorageClass", upload.StorageClass));

            if (upload.Owner is { } owner)
            {
                element.Add(Owner(owner));
            }

            root.Add(element);
        }

        foreach (var prefix in result.CommonPrefixes)
        {
            root.Add(
                new XElement(
                    Namespace + "CommonPrefixes",
                    new XElement(Namespace + "Prefix", prefix)));
        }

        return Serialize(root);
    }

    public static string CompleteMultipartUpload(S3CompleteMultipartUploadResult result)
    {
        var root = new XElement(
            Namespace + "CompleteMultipartUploadResult",
            new XElement(Namespace + "Location", result.Location),
            new XElement(Namespace + "Bucket", result.Bucket),
            new XElement(Namespace + "Key", result.Key),
            new XElement(Namespace + "ETag", QuoteETag(result.ETag)));

        return Serialize(root);
    }

    public static string Error(S3Error error)
    {
        var root = new XElement(
            "Error",
            new XElement("Code", error.Code),
            new XElement("Message", error.Message));

        if (error.Resource is not null)
        {
            root.Add(new XElement("Resource", error.Resource));
        }

        if (error.RequestId is not null)
        {
            root.Add(new XElement("RequestId", error.RequestId));
        }

        return Serialize(root);
    }

    /// <summary>Parses a <c>POST ?delete</c> body. Returns <see langword="false"/> for malformed XML.</summary>
    public static bool TryParseDeleteRequest(string? xml, out S3DeleteRequest? request)
    {
        request = null;

        if (string.IsNullOrWhiteSpace(xml))
        {
            return false;
        }

        try
        {
            using var reader = XmlReader.Create(
                new StringReader(xml),
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                });

            var document = XDocument.Load(reader);
            var root = document.Root;

            if (root is null || root.Name.LocalName != "Delete")
            {
                return false;
            }

            var objects = new List<S3ObjectIdentifier>();

            foreach (var element in root.Elements())
            {
                if (element.Name.LocalName != "Object")
                {
                    continue;
                }

                var key = ChildValue(element, "Key");
                if (string.IsNullOrEmpty(key))
                {
                    return false;
                }

                objects.Add(new S3ObjectIdentifier(key, ChildValue(element, "VersionId")));
            }

            var quiet = string.Equals(
                ChildValue(root, "Quiet"),
                "true",
                StringComparison.OrdinalIgnoreCase);

            request = new S3DeleteRequest(objects, quiet);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses a <c>CompleteMultipartUpload</c> body. Returns <see langword="false"/> when the
    /// document is malformed or a part entry lacks a numeric number or an ETag.
    /// </summary>
    public static bool TryParseCompleteMultipartUpload(
        string? xml,
        out S3CompleteMultipartUploadRequest? request)
    {
        request = null;

        if (string.IsNullOrWhiteSpace(xml))
        {
            return false;
        }

        try
        {
            using var reader = XmlReader.Create(
                new StringReader(xml),
                new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                });

            var document = XDocument.Load(reader);
            var root = document.Root;

            if (root is null || root.Name.LocalName != "CompleteMultipartUpload")
            {
                return false;
            }

            var parts = new List<S3CompletedPart>();

            foreach (var element in root.Elements())
            {
                if (element.Name.LocalName != "Part")
                {
                    continue;
                }

                if (!int.TryParse(
                        ChildValue(element, "PartNumber"),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var partNumber))
                {
                    return false;
                }

                var etag = ChildValue(element, "ETag");
                if (string.IsNullOrWhiteSpace(etag))
                {
                    return false;
                }

                parts.Add(new S3CompletedPart(partNumber, etag.Trim()));
            }

            request = new S3CompleteMultipartUploadRequest(parts);
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>Formats a timestamp the way S3 renders <c>LastModified</c> and <c>CreationDate</c>.</summary>
    public static string FormatTimestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);

    /// <summary>Wraps an ETag in the double quotes S3 uses in XML.</summary>
    public static string QuoteETag(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value;
        }

        return "\"" + value + "\"";
    }

    private static XElement VersionEntry(S3ObjectVersionInfo version)
    {
        var element = new XElement(
            Namespace + (version.IsDeleteMarker ? "DeleteMarker" : "Version"),
            new XElement(Namespace + "Key", version.Key),
            new XElement(Namespace + "VersionId", version.VersionId),
            new XElement(Namespace + "IsLatest", version.IsLatest),
            new XElement(Namespace + "LastModified", FormatTimestamp(version.LastModified)));

        if (!version.IsDeleteMarker)
        {
            element.Add(
                new XElement(Namespace + "ETag", QuoteETag(version.ETag)),
                new XElement(Namespace + "Size", version.Size),
                new XElement(Namespace + "StorageClass", version.StorageClass));
        }

        if (version.Owner is { } owner)
        {
            element.Add(Owner(owner));
        }

        return element;
    }

    private static XElement Owner(S3Owner owner)
    {
        var element = new XElement(
            Namespace + "Owner",
            new XElement(Namespace + "ID", owner.Id));

        if (owner.DisplayName is not null)
        {
            element.Add(new XElement(Namespace + "DisplayName", owner.DisplayName));
        }

        return element;
    }

    private static void AddOptional(XElement parent, string name, string? value)
    {
        if (value is not null)
        {
            parent.Add(new XElement(Namespace + name, value));
        }
    }

    private static string? ChildValue(XElement parent, string name)
    {
        foreach (var element in parent.Elements())
        {
            if (element.Name.LocalName == name)
            {
                return element.Value;
            }
        }

        return null;
    }

    private static string Serialize(XElement root)
        => Declaration + "\n" + root.ToString(SaveOptions.DisableFormatting);
}
