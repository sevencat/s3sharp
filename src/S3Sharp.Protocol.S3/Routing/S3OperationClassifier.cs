namespace S3Sharp.Protocol.S3.Routing;

using System.Globalization;

/// <summary>
/// Classifies a resolved request once. Nothing here reads a body or a header other
/// than the copy-source flag, so the result is cheap enough to use for routing,
/// metrics, and structured logging from a single place.
/// </summary>
public static class S3OperationClassifier
{
    private static readonly string[] UnsupportedBucketSubresources =
    [
        "accelerate",
        "acl",
        "analytics",
        "cors",
        "encryption",
        "intelligent-tiering",
        "inventory",
        "lifecycle",
        "logging",
        "metrics",
        "notification",
        "object-lock",
        "ownershipControls",
        "publicAccessBlock",
        "replication",
        "requestPayment",
        "tagging",
        "versioning",
        "website",
    ];

    private static readonly string[] UnsupportedObjectSubresources =
    [
        "acl",
        "attributes",
        "legal-hold",
        "restore",
        "retention",
        "select",
        "tagging",
        "torrent",
    ];

    /// <summary>
    /// Classifies a request. Unknown methods and known-but-unimplemented
    /// subresources fall through to an <c>Unsupported*</c> operation instead of
    /// throwing, so one bad request never takes down the dispatcher.
    /// </summary>
    /// <param name="address">Previously resolved request target.</param>
    /// <param name="method">HTTP method, compared case-sensitively as sent.</param>
    /// <param name="query">Query keys and their first value; the comparer decides case sensitivity.</param>
    /// <param name="hasCopySource">Whether <c>x-amz-copy-source</c> is present.</param>
    public static S3Operation Classify(
        S3Address address,
        string method,
        IReadOnlyDictionary<string, string?> query,
        bool hasCopySource = false)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(query);

        return address switch
        {
            S3ServiceAddress => ClassifyService(method),
            S3BucketAddress bucket => ClassifyBucket(method, query, bucket.BucketName),
            S3ObjectAddress obj => ClassifyObject(method, query, obj.BucketName, obj.ObjectKey, hasCopySource),
            _ => throw new ArgumentOutOfRangeException(
                nameof(address),
                address,
                "Unknown S3 address type."),
        };
    }

    private static S3Operation ClassifyService(string method) =>
        method == "GET" ? new ListBucketsOperation() : new UnsupportedServiceOperation();

    private static S3Operation ClassifyBucket(
        string method,
        IReadOnlyDictionary<string, string?> query,
        string bucketName)
    {
        if (method == "OPTIONS")
        {
            return new S3CorsPreflightOperation(bucketName);
        }

        if (query.ContainsKey("location"))
        {
            return new GetBucketLocationOperation(bucketName);
        }

        if (query.ContainsKey("policy"))
        {
            return method switch
            {
                "GET" => new GetBucketPolicyOperation(bucketName),
                "PUT" => new PutBucketPolicyOperation(bucketName),
                "DELETE" => new DeleteBucketPolicyOperation(bucketName),
                _ => new UnsupportedBucketOperation(bucketName, "policy"),
            };
        }

        if (query.ContainsKey("versions"))
        {
            return new ListObjectVersionsOperation(bucketName);
        }

        if (query.ContainsKey("delete"))
        {
            return method == "POST"
                ? new DeleteObjectsOperation(bucketName)
                : new UnsupportedBucketOperation(bucketName, "delete");
        }

        if (query.ContainsKey("uploads"))
        {
            return method == "GET"
                ? new ListMultipartUploadsOperation(bucketName)
                : new UnsupportedBucketOperation(bucketName, "uploads");
        }

        if (FindSubresource(query, UnsupportedBucketSubresources) is { } subresource)
        {
            return new UnsupportedBucketOperation(bucketName, subresource);
        }

        return method switch
        {
            "PUT" => new CreateBucketOperation(bucketName),
            "HEAD" => new HeadBucketOperation(bucketName),
            "DELETE" => new DeleteBucketOperation(bucketName),
            "GET" => new ListObjectsOperation(
                bucketName,
                IsListTypeV2(query)),
            _ => new UnsupportedBucketOperation(bucketName, null),
        };
    }

    private static S3Operation ClassifyObject(
        string method,
        IReadOnlyDictionary<string, string?> query,
        string bucketName,
        string objectKey,
        bool hasCopySource)
    {
        if (method == "OPTIONS")
        {
            return new S3CorsPreflightOperation(bucketName);
        }

        // Multipart requests carry uploadId/partNumber/uploads as query keys; they have to be
        // recognized before the generic subresource list would claim them as unsupported.
        if (query.TryGetValue("uploadId", out var uploadId))
        {
            if (string.IsNullOrEmpty(uploadId))
            {
                return new UnsupportedObjectOperation(bucketName, objectKey, "uploadId");
            }

            if (query.TryGetValue("partNumber", out var rawPartNumber))
            {
                if (method == "PUT"
                    && int.TryParse(
                        rawPartNumber,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var partNumber))
                {
                    return new UploadPartOperation(bucketName, objectKey, uploadId, partNumber);
                }

                return new UnsupportedObjectOperation(bucketName, objectKey, "partNumber");
            }

            return method switch
            {
                "POST" => new CompleteMultipartUploadOperation(bucketName, objectKey, uploadId),
                "DELETE" => new AbortMultipartUploadOperation(bucketName, objectKey, uploadId),
                "GET" => new ListPartsOperation(bucketName, objectKey, uploadId),
                _ => new UnsupportedObjectOperation(bucketName, objectKey, "uploadId"),
            };
        }

        if (query.ContainsKey("uploads"))
        {
            return method == "POST"
                ? new CreateMultipartUploadOperation(bucketName, objectKey)
                : new UnsupportedObjectOperation(bucketName, objectKey, "uploads");
        }

        if (FindSubresource(query, UnsupportedObjectSubresources) is { } subresource)
        {
            return new UnsupportedObjectOperation(bucketName, objectKey, subresource);
        }

        return method switch
        {
            "PUT" => hasCopySource
                ? new CopyObjectOperation(bucketName, objectKey)
                : new PutObjectOperation(bucketName, objectKey),
            "GET" => new GetObjectOperation(bucketName, objectKey),
            "HEAD" => new HeadObjectOperation(bucketName, objectKey),
            "DELETE" => new DeleteObjectOperation(bucketName, objectKey),
            _ => new UnsupportedObjectOperation(bucketName, objectKey, null),
        };
    }

    private static bool IsListTypeV2(IReadOnlyDictionary<string, string?> query) =>
        query.TryGetValue("list-type", out var value)
        && string.Equals(value, "2", StringComparison.Ordinal);

    private static string? FindSubresource(
        IReadOnlyDictionary<string, string?> query,
        string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (query.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
