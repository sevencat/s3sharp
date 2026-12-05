using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using S3Sharp.Protocol.S3.Auth;
using S3Sharp.Protocol.S3.Integrity;
using S3Sharp.Protocol.S3.Policies;
using S3Sharp.Protocol.S3.Routing;
using S3Sharp.Protocol.S3.Serialization;
using S3Sharp.Protocol.S3.Streaming;
using S3Sharp.Protocol.S3.Validation;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Serves the S3 data plane over the host's HTTP pipeline: it resolves the
/// target, authenticates the SigV4 signature once, and dispatches the handful of
/// object and bucket operations DJI docks and ordinary S3 clients need.
/// </summary>
/// <remarks>
/// The handler is registered as a singleton but keeps no per-request state; the
/// metadata store and object store are resolved on each request so a host that
/// only uses the STS branch can start without a data plane configured.
/// </remarks>
internal sealed class S3Endpoint
{
    private const string ContentSha256Header = "x-amz-content-sha256";
    private const string DecodedContentLengthHeader = "x-amz-decoded-content-length";
    private const string ContentMd5Header = "content-md5";
    private const string CopySourceHeader = "x-amz-copy-source";
    private const string CopySourceIfMatchHeader = "x-amz-copy-source-if-match";
    private const string CopySourceIfNoneMatchHeader = "x-amz-copy-source-if-none-match";
    private const string CopySourceIfModifiedSinceHeader = "x-amz-copy-source-if-modified-since";
    private const string CopySourceIfUnmodifiedSinceHeader = "x-amz-copy-source-if-unmodified-since";
    private const string MetadataDirectiveHeader = "x-amz-metadata-directive";
    private const string StorageClassHeader = "x-amz-storage-class";
    private const string MetadataPrefix = "x-amz-meta-";
    private const string ChecksumHeaderPrefix = "x-amz-checksum-";
    private const string DefaultContentType = "application/octet-stream";
    private const string DefaultStorageClass = "STANDARD";
    private const int CopyBufferSize = 64 * 1024;
    private const int MaxPolicyLength = 20 * 1024;

    private static readonly IReadOnlyDictionary<S3ChecksumAlgorithm, string> EmptyChecksums =
        new Dictionary<S3ChecksumAlgorithm, string>();

    private readonly S3AddressingOptions _addressing;
    private readonly TimeProvider _time;

    public S3Endpoint(IOptions<S3SharpOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _addressing = options.Value.Addressing;
        _time = time;
    }

    public async Task HandleAsync(HttpContext context)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var cancellationToken = context.RequestAborted;

        var services = context.RequestServices;
        var store = services.GetService<MetadataStore>();
        var objects = services.GetService<XlObjectStore>();
        var authenticator = services.GetService<S3RequestAuthenticator>();
        if (store is null || objects is null || authenticator is null)
        {
            await WriteErrorAsync(
                context,
                requestId,
                S3ErrorCodes.InternalError,
                "The storage backend is not configured.");
            return;
        }

        var path = context.Request.Path.ToUriComponent();
        if (string.IsNullOrEmpty(path))
        {
            path = "/";
        }

        if (!S3AddressResolver.TryResolve(
                context.Request.Host.Value ?? string.Empty,
                path,
                _addressing,
                out var address))
        {
            await WriteErrorAsync(
                context,
                requestId,
                S3ErrorCodes.InvalidRequest,
                "The request target is not a valid S3 path.");
            return;
        }

        var query = FlattenQuery(context.Request.Query);
        var operation = S3OperationClassifier.Classify(
            address,
            context.Request.Method,
            query,
            context.Request.Headers.ContainsKey(CopySourceHeader));

        var authentication = await authenticator.AuthenticateAsync(
            context.Request.ToSigV4Request(),
            expectedPayloadHash: null,
            cancellationToken);
        if (!authentication.Succeeded)
        {
            await S3SharpErrors.WriteAsync(context, authentication.Error! with { RequestId = requestId });
            return;
        }

        var identity = authentication.Identity!;
        var hideMissingObjects = false;
        if (identity.IsAnonymous)
        {
            var grant = await AuthorizeAnonymousAsync(store, operation, cancellationToken);
            if (!grant.IsAllowed)
            {
                await WriteErrorAsync(
                    context,
                    requestId,
                    S3ErrorCodes.AccessDenied,
                    "Access Denied.");
                return;
            }

            // Without s3:ListBucket, S3 answers 403 for a missing key so that an
            // anonymous caller cannot probe which keys exist.
            hideMissingObjects = !grant.CanListBucket;
        }

        if (!IsAllowed(operation, identity))
        {
            await WriteErrorAsync(
                context,
                requestId,
                S3ErrorCodes.AccessDenied,
                "Access to this resource is denied by the session policy.");
            return;
        }

        var scope = new OperationScope(
            context,
            store,
            objects,
            new MultipartUploadService(store, objects, _time),
            authentication,
            requestId,
            _time.GetUtcNow().ToUnixTimeMilliseconds(),
            hideMissingObjects);

        await DispatchAsync(scope, operation, query);
    }

    private static async Task DispatchAsync(
        OperationScope scope,
        S3Operation operation,
        IReadOnlyDictionary<string, string?> query)
    {
        try
        {
            switch (operation)
            {
                case ListBucketsOperation:
                    await ListBucketsAsync(scope);
                    break;
                case CreateBucketOperation create:
                    await CreateBucketAsync(scope, create.BucketName);
                    break;
                case HeadBucketOperation head:
                    await HeadBucketAsync(scope, head.BucketName);
                    break;
                case GetBucketLocationOperation location:
                    await GetBucketLocationAsync(scope, location.BucketName);
                    break;
                case GetBucketPolicyOperation policy:
                    await GetBucketPolicyAsync(scope, policy.BucketName);
                    break;
                case PutBucketPolicyOperation putPolicy:
                    await PutBucketPolicyAsync(scope, putPolicy.BucketName);
                    break;
                case DeleteBucketPolicyOperation deletePolicy:
                    await DeleteBucketPolicyAsync(scope, deletePolicy.BucketName);
                    break;
                case DeleteBucketOperation delete:
                    await DeleteBucketAsync(scope, delete.BucketName);
                    break;
                case ListObjectsOperation list:
                    await ListObjectsAsync(scope, list.BucketName, query, list.IsV2);
                    break;
                case PutObjectOperation put:
                    await PutObjectAsync(scope, put.BucketName, put.ObjectKey);
                    break;
                case GetObjectOperation get:
                    await GetObjectAsync(scope, get.BucketName, get.ObjectKey, head: false);
                    break;
                case HeadObjectOperation headObject:
                    await GetObjectAsync(scope, headObject.BucketName, headObject.ObjectKey, head: true);
                    break;
                case DeleteObjectOperation deleteObject:
                    await DeleteObjectAsync(scope, deleteObject.BucketName, deleteObject.ObjectKey);
                    break;
                case DeleteObjectsOperation deleteObjects:
                    await DeleteObjectsAsync(scope, deleteObjects.BucketName);
                    break;
                case CopyObjectOperation copy:
                    await CopyObjectAsync(scope, copy.BucketName, copy.ObjectKey);
                    break;
                case ListObjectVersionsOperation versions:
                    await ListObjectVersionsAsync(scope, versions.BucketName, query);
                    break;
                case CreateMultipartUploadOperation createUpload:
                    await CreateMultipartUploadAsync(scope, createUpload.BucketName, createUpload.ObjectKey);
                    break;
                case UploadPartOperation uploadPart:
                    await UploadPartAsync(
                        scope,
                        uploadPart.BucketName,
                        uploadPart.ObjectKey,
                        uploadPart.UploadId,
                        uploadPart.PartNumber);
                    break;
                case CompleteMultipartUploadOperation completeUpload:
                    await CompleteMultipartUploadAsync(
                        scope,
                        completeUpload.BucketName,
                        completeUpload.ObjectKey,
                        completeUpload.UploadId);
                    break;
                case AbortMultipartUploadOperation abortUpload:
                    await AbortMultipartUploadAsync(
                        scope,
                        abortUpload.BucketName,
                        abortUpload.ObjectKey,
                        abortUpload.UploadId);
                    break;
                case ListPartsOperation listParts:
                    await ListPartsAsync(
                        scope,
                        listParts.BucketName,
                        listParts.ObjectKey,
                        listParts.UploadId,
                        query);
                    break;
                case ListMultipartUploadsOperation listUploads:
                    await ListMultipartUploadsAsync(scope, listUploads.BucketName, query);
                    break;
                default:
                    await NotImplementedAsync(scope, Describe(operation));
                    break;
            }
        }
        catch (MetadataNotFoundException)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                scope.HideMissingObjects ? S3ErrorCodes.AccessDenied : S3ErrorCodes.NoSuchBucket,
                scope.HideMissingObjects
                    ? "Access Denied."
                    : "The specified bucket does not exist.");
        }
        catch (MetadataTokenException exception)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidArgument,
                exception.Message);
        }
        catch (AwsChunkedException exception)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                exception.ErrorCode,
                exception.Message);
        }
        catch (XlObjectNotFoundException)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchKey,
                "The specified key does not exist.");
        }
    }

    /// <summary>
    /// A temporary session is constrained by its own policy; a static key and a
    /// session issued without a policy are unrestricted.
    /// </summary>
    private static bool IsAllowed(S3Operation operation, S3Identity identity)
    {
        if (!identity.IsTemporary || identity.PolicyJson is null)
        {
            return true;
        }

        return operation switch
        {
            CreateBucketOperation create => Allows("s3:CreateBucket", create.BucketName, null),
            HeadBucketOperation head => Allows("s3:ListBucket", head.BucketName, null),
            GetBucketLocationOperation location => Allows("s3:GetBucketLocation", location.BucketName, null),
            GetBucketPolicyOperation policy => Allows("s3:GetBucketPolicy", policy.BucketName, null),
            PutBucketPolicyOperation putPolicy => Allows("s3:PutBucketPolicy", putPolicy.BucketName, null),
            DeleteBucketPolicyOperation deletePolicy => Allows("s3:DeleteBucketPolicy", deletePolicy.BucketName, null),
            DeleteBucketOperation delete => Allows("s3:DeleteBucket", delete.BucketName, null),
            ListObjectsOperation list => Allows("s3:ListBucket", list.BucketName, null),
            PutObjectOperation put => Allows("s3:PutObject", put.BucketName, put.ObjectKey),
            CopyObjectOperation copy => Allows("s3:PutObject", copy.BucketName, copy.ObjectKey),
            GetObjectOperation get => Allows("s3:GetObject", get.BucketName, get.ObjectKey),
            HeadObjectOperation headObject => Allows("s3:GetObject", headObject.BucketName, headObject.ObjectKey),
            DeleteObjectOperation deleteObject => Allows("s3:DeleteObject", deleteObject.BucketName, deleteObject.ObjectKey),
            // The keys of a DeleteObjects request live in the body, which is read
            // after this check; DeleteObjectsAsync applies s3:DeleteObject itself.
            DeleteObjectsOperation => true,
            CreateMultipartUploadOperation createUpload => Allows("s3:PutObject", createUpload.BucketName, createUpload.ObjectKey),
            UploadPartOperation uploadPart => Allows("s3:PutObject", uploadPart.BucketName, uploadPart.ObjectKey),
            CompleteMultipartUploadOperation completeUpload => Allows("s3:PutObject", completeUpload.BucketName, completeUpload.ObjectKey),
            AbortMultipartUploadOperation abortUpload => Allows("s3:AbortMultipartUpload", abortUpload.BucketName, abortUpload.ObjectKey),
            ListObjectVersionsOperation versions => Allows("s3:ListBucketVersions", versions.BucketName, null),
            ListPartsOperation listParts => Allows("s3:ListMultipartUploadParts", listParts.BucketName, listParts.ObjectKey),
            ListMultipartUploadsOperation listUploads => Allows("s3:ListBucketMultipartUploads", listUploads.BucketName, null),
            _ => true,
        };

        bool Allows(string action, string bucket, string? key)
            => S3PolicyEvaluator.IsAllowed(action, bucket, key, identity.PolicyJson, parentPolicyJson: null);
    }

    /// <summary>
    /// Decides an unsigned request. Only read operations are mapped to a bucket
    /// policy action; everything else is denied outright, so a policy that grants
    /// <c>s3:PutObject</c> to <c>"Principal": "*"</c> cannot turn the data plane
    /// into an open drop box.
    /// </summary>
    private static async Task<AnonymousGrant> AuthorizeAnonymousAsync(
        MetadataStore store,
        S3Operation operation,
        CancellationToken cancellationToken)
    {
        if (AnonymousAction(operation) is not { } target)
        {
            return default;
        }

        var stored = await store.FindBucketPolicyAsync(target.Bucket, cancellationToken);
        if (stored is null
            || !S3Policy.TryParse(stored.Document, out var policy, out _)
            || policy is null
            || !policy.IsAllowedForAnonymous(target.Action, target.Bucket, target.Key))
        {
            return default;
        }

        return new AnonymousGrant(
            IsAllowed: true,
            CanListBucket: policy.IsAllowedForAnonymous("s3:ListBucket", target.Bucket, null));
    }

    /// <summary>
    /// Maps an operation an anonymous caller may attempt to the bucket policy
    /// action that governs it. Anything absent from this table is denied, which
    /// keeps anonymous requests read-only.
    /// </summary>
    private static (string Action, string Bucket, string? Key)? AnonymousAction(S3Operation operation)
        => operation switch
        {
            HeadBucketOperation head => ("s3:ListBucket", head.BucketName, null),
            GetBucketLocationOperation location => ("s3:GetBucketLocation", location.BucketName, null),
            ListObjectsOperation list => ("s3:ListBucket", list.BucketName, null),
            ListObjectVersionsOperation versions => ("s3:ListBucketVersions", versions.BucketName, null),
            GetObjectOperation get => ("s3:GetObject", get.BucketName, get.ObjectKey),
            HeadObjectOperation headObject => ("s3:GetObject", headObject.BucketName, headObject.ObjectKey),
            _ => null,
        };

    private static string Describe(S3Operation operation) => operation switch
    {
        UnsupportedServiceOperation => "service request",
        UnsupportedBucketOperation bucket => bucket.Subresource ?? "bucket method",
        UnsupportedObjectOperation obj => obj.Subresource ?? "object method",
        S3CorsPreflightOperation => "CORS preflight",
        ListObjectVersionsOperation => "ListObjectVersions",
        CopyObjectOperation => "CopyObject",
        CreateMultipartUploadOperation => "CreateMultipartUpload",
        UploadPartOperation => "UploadPart",
        CompleteMultipartUploadOperation => "CompleteMultipartUpload",
        AbortMultipartUploadOperation => "AbortMultipartUpload",
        ListPartsOperation => "ListParts",
        ListMultipartUploadsOperation => "ListMultipartUploads",
        _ => operation.GetType().Name,
    };

    private static IReadOnlyDictionary<string, string?> FlattenQuery(IQueryCollection query)
    {
        var result = new Dictionary<string, string?>(query.Count, StringComparer.Ordinal);
        foreach (var pair in query)
        {
            result[pair.Key] = pair.Value.Count > 0 ? pair.Value[0] : null;
        }

        return result;
    }

    private static Task WriteXmlAsync(HttpContext context, int statusCode, string xml)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/xml; charset=utf-8";
        return context.Response.WriteAsync(xml, context.RequestAborted);
    }

    private static Task WriteErrorAsync(
        HttpContext context,
        string requestId,
        string code,
        string message,
        string? resource = null)
        => S3SharpErrors.WriteAsync(
            context,
            new S3Error(code, message, resource, requestId));

    private static Task NotImplementedAsync(OperationScope scope, string operation)
        => WriteErrorAsync(
            scope.Http,
            scope.RequestId,
            S3ErrorCodes.NotImplemented,
            $"The {operation} operation is not implemented.");

    private static async Task ListBucketsAsync(OperationScope scope)
    {
        var buckets = await scope.Store.ListBucketsAsync(scope.CancellationToken);
        var items = new List<S3BucketInfo>(buckets.Count);
        foreach (var bucket in buckets)
        {
            items.Add(new S3BucketInfo(
                bucket.Name,
                DateTimeOffset.FromUnixTimeMilliseconds(bucket.CreatedAtMs)));
        }

        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.ListBuckets(new S3ListBucketsResult(items)));
    }

    private static async Task CreateBucketAsync(OperationScope scope, string bucket)
    {
        if (!S3NameValidator.IsValidBucketName(bucket))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidBucketName,
                $"The bucket name '{bucket}' is not valid.");
            return;
        }

        // The body only carries an optional LocationConstraint, which this single
        // region server ignores; drain it so the connection stays reusable.
        await scope.Http.Request.Body.CopyToAsync(Stream.Null, scope.CancellationToken);

        try
        {
            await scope.Store.CreateBucketAsync(
                new BucketRecord(
                    bucket,
                    scope.Identity.AccessKeyId,
                    scope.NowMs,
                    BucketVersioning.Off,
                    ObjectLockEnabled: false),
                scope.CancellationToken);
        }
        catch (MetadataConflictException)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.BucketAlreadyOwnedByYou,
                $"Your previous request to create the named bucket succeeded and you already own it.");
            return;
        }

        scope.Http.Response.StatusCode = StatusCodes.Status200OK;
        scope.Http.Response.Headers.Location = "/" + bucket;
    }

    private static async Task HeadBucketAsync(OperationScope scope, string bucket)
    {
        var record = await scope.Store.FindBucketAsync(bucket, scope.CancellationToken);
        if (record is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchBucket,
                "The specified bucket does not exist.");
            return;
        }

        scope.Http.Response.StatusCode = StatusCodes.Status200OK;
        scope.Http.Response.Headers["x-amz-bucket-region"] = "us-east-1";
    }

    private static async Task GetBucketLocationAsync(OperationScope scope, string bucket)
    {
        var record = await scope.Store.FindBucketAsync(bucket, scope.CancellationToken);
        if (record is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchBucket,
                "The specified bucket does not exist.");
            return;
        }

        // This deployment is single-region; clients such as mc call this before
        // every transfer, so an explicit empty constraint keeps them on track.
        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.LocationConstraint(region: null));
    }

    /// <summary>
    /// Returns the raw policy document. S3 serves this subresource as JSON rather
    /// than as an XML envelope, so the stored text goes back unchanged.
    /// </summary>
    private static async Task GetBucketPolicyAsync(OperationScope scope, string bucket)
    {
        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        var policy = await scope.Store.FindBucketPolicyAsync(bucket, scope.CancellationToken);
        if (policy is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchBucketPolicy,
                "The bucket policy does not exist.");
            return;
        }

        var response = scope.Http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/json";
        await response.WriteAsync(policy.Document, scope.CancellationToken);
    }

    /// <summary>
    /// Replaces the bucket policy. The document must parse as a policy, because
    /// the data plane evaluates it for every anonymous request.
    /// </summary>
    private static async Task PutBucketPolicyAsync(OperationScope scope, string bucket)
    {
        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        string document;
        try
        {
            using var reader = new StreamReader(
                scope.Http.Request.Body,
                System.Text.Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 1024,
                leaveOpen: true);
            document = await reader.ReadToEndAsync(scope.CancellationToken);
        }
        catch (IOException)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InternalError,
                "The policy document could not be read.");
            return;
        }

        if (document.Length > MaxPolicyLength)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.MalformedPolicy,
                "The policy document is larger than 20 KB.");
            return;
        }

        if (!S3Policy.TryParse(document, out _, out var error))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.MalformedPolicy,
                error ?? "The policy document is not valid.");
            return;
        }

        await scope.Store.PutBucketPolicyAsync(
            new BucketPolicyRecord(bucket, document, scope.NowMs),
            scope.CancellationToken);

        scope.Http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>Removes the bucket policy; a bucket without one is not an error.</summary>
    private static async Task DeleteBucketPolicyAsync(OperationScope scope, string bucket)
    {
        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        await scope.Store.DeleteBucketPolicyAsync(bucket, scope.CancellationToken);
        scope.Http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task DeleteBucketAsync(OperationScope scope, string bucket)
    {
        try
        {
            await scope.Store.DeleteBucketAsync(bucket, scope.CancellationToken);
        }
        catch (MetadataNotFoundException)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchBucket,
                "The specified bucket does not exist.");
            return;
        }
        catch (MetadataConflictException)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.BucketNotEmpty,
                "The bucket you tried to delete is not empty.");
            return;
        }

        scope.Http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task ListObjectsAsync(
        OperationScope scope,
        string bucket,
        IReadOnlyDictionary<string, string?> query,
        bool isV2)
    {
        var maxKeys = 1000;
        if (query.TryGetValue("max-keys", out var rawMaxKeys) && rawMaxKeys is not null
            && (!int.TryParse(rawMaxKeys, NumberStyles.None, CultureInfo.InvariantCulture, out maxKeys)
                || maxKeys < 0))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidArgument,
                "The max-keys parameter must be a non-negative integer.");
            return;
        }

        var prefix = query.GetValueOrDefault("prefix");
        var delimiter = query.GetValueOrDefault("delimiter");
        var continuationToken = isV2 ? query.GetValueOrDefault("continuation-token") : null;
        var startAfter = isV2 ? query.GetValueOrDefault("start-after") : null;
        var marker = isV2 ? null : query.GetValueOrDefault("marker");

        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchBucket,
                "The specified bucket does not exist.");
            return;
        }

        var listing = isV2
            ? await scope.Store.ListObjectsAsync(
                bucket,
                new ListObjectsOptions(prefix, delimiter, maxKeys, continuationToken, startAfter),
                scope.CancellationToken)
            : await scope.Store.ListObjectsV1Async(
                bucket,
                prefix,
                delimiter,
                maxKeys,
                marker,
                scope.CancellationToken);

        var items = new List<S3ObjectInfo>(listing.Objects.Count);
        foreach (var record in listing.Objects)
        {
            items.Add(new S3ObjectInfo(
                record.Key,
                DateTimeOffset.FromUnixTimeMilliseconds(record.LastModifiedMs),
                record.ETag,
                record.Size,
                record.StorageClass));
        }

        if (!isV2)
        {
            // V1 continues from NextMarker, which carries whatever the store handed
            // back for the previous page; a plain key would repeat the common prefix
            // a page ended inside of.
            await WriteXmlAsync(
                scope.Http,
                StatusCodes.Status200OK,
                S3Xml.ListObjectsV1(new S3ListObjectsV1Result(
                    bucket,
                    items,
                    listing.CommonPrefixes,
                    Prefix: prefix,
                    Delimiter: delimiter,
                    Marker: marker,
                    NextMarker: listing.NextContinuationToken,
                    MaxKeys: maxKeys,
                    IsTruncated: listing.IsTruncated)));
            return;
        }

        var result = new S3ListObjectsV2Result(
            bucket,
            items,
            listing.CommonPrefixes,
            Prefix: prefix,
            Delimiter: delimiter,
            MaxKeys: maxKeys,
            KeyCount: items.Count + listing.CommonPrefixes.Count,
            IsTruncated: listing.IsTruncated,
            ContinuationToken: continuationToken,
            NextContinuationToken: listing.NextContinuationToken,
            StartAfter: startAfter);

        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.ListObjectsV2(result));
    }

    /// <summary>
    /// Copies one object inside the server. <c>mc mirror</c>, <c>s3cmd cp</c> and
    /// <c>aws s3 cp s3://a s3://b</c> all go through this instead of a download
    /// followed by an upload.
    /// </summary>
    private static async Task CopyObjectAsync(OperationScope scope, string bucket, string key)
    {
        var request = scope.Http.Request;

        if (!S3NameValidator.IsValidObjectKey(key))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidArgument,
                "The object key is not valid.");
            return;
        }

        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        if (!TryParseCopySource(
                request.Headers[CopySourceHeader].ToString(),
                out var sourceBucket,
                out var sourceKey))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidArgument,
                "The x-amz-copy-source header must identify an existing bucket and key.");
            return;
        }

        if (await scope.Store.FindBucketAsync(sourceBucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        var source = await scope.Store.FindObjectAsync(
            sourceBucket,
            sourceKey,
            versionId: null,
            scope.CancellationToken);
        if (source is null || source.IsDeleteMarker)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchKey,
                "The specified key does not exist.");
            return;
        }

        if (CopySourcePreconditionFailed(request, source))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.PreconditionFailed,
                "At least one of the preconditions you specified did not hold.");
            return;
        }

        // A plain copy keeps the source's metadata; REPLACE takes the headers of
        // this request instead, which is how a client retags an object in place.
        var replaceMetadata = string.Equals(
            request.Headers[MetadataDirectiveHeader].ToString(),
            "REPLACE",
            StringComparison.OrdinalIgnoreCase);

        var contentType = replaceMetadata
            ? (string.IsNullOrWhiteSpace(request.ContentType) ? DefaultContentType : request.ContentType)
            : source.ContentType;
        var storageClass = replaceMetadata
            ? (string.IsNullOrWhiteSpace(request.Headers[StorageClassHeader].ToString())
                ? DefaultStorageClass
                : request.Headers[StorageClassHeader].ToString())
            : source.StorageClass;
        var metadataJson = replaceMetadata ? CollectMetadata(request) : source.MetadataJson;

        var replaced = await scope.Store.FindObjectAsync(
            bucket,
            key,
            versionId: null,
            scope.CancellationToken);
        if (replaced is not null)
        {
            await scope.Store.DeleteObjectVersionAsync(
                bucket,
                key,
                replaced.VersionId,
                scope.CancellationToken);
        }

        var record = new ObjectRecord(
            bucket,
            key,
            VersionId: "null",
            IsLatest: true,
            IsDeleteMarker: false,
            Size: source.Size,
            ETag: source.ETag,
            LastModifiedMs: scope.NowMs,
            ContentType: contentType,
            StorageClass: storageClass,
            MetadataJson: metadataJson,
            OwnerId: scope.Identity.AccessKeyId,
            BlobPath: null);

        // The source stream is closed before the replaced blob is deleted: copying
        // an object onto itself with REPLACE would otherwise unlink the file the
        // writer is still reading from.
        ObjectRecord committed;
        var content = await scope.Objects.GetAsync(source, scope.CancellationToken);
        try
        {
            committed = await scope.Objects.PutAsync(record, content, scope.CancellationToken);
        }
        finally
        {
            await content.DisposeAsync();
        }

        if (replaced is not null)
        {
            await scope.Objects.DeleteAsync(replaced, scope.CancellationToken);
        }

        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.CopyObjectResult(new S3CopyObjectResult(
                DateTimeOffset.FromUnixTimeMilliseconds(committed.LastModifiedMs),
                committed.ETag)));
    }

    /// <summary>
    /// Lists object versions. Versioning is off, so every object has exactly one
    /// version (<c>"null"</c>) and a client that probes for the version listing
    /// gets the current keys rather than an error.
    /// </summary>
    private static async Task ListObjectVersionsAsync(
        OperationScope scope,
        string bucket,
        IReadOnlyDictionary<string, string?> query)
    {
        if (!TryReadCount(query, "max-keys", 1000, out var maxKeys, out var error))
        {
            await WriteErrorAsync(scope.Http, scope.RequestId, S3ErrorCodes.InvalidArgument, error);
            return;
        }

        var prefix = query.GetValueOrDefault("prefix");
        var delimiter = query.GetValueOrDefault("delimiter");
        var keyMarker = query.GetValueOrDefault("key-marker");
        var versionIdMarker = query.GetValueOrDefault("version-id-marker");

        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        var listing = await scope.Store.ListObjectsV1Async(
            bucket,
            prefix,
            delimiter,
            maxKeys,
            keyMarker,
            scope.CancellationToken);

        var versions = new List<S3ObjectVersionInfo>(listing.Objects.Count);
        foreach (var record in listing.Objects)
        {
            versions.Add(new S3ObjectVersionInfo(
                record.Key,
                record.VersionId,
                record.IsLatest,
                DateTimeOffset.FromUnixTimeMilliseconds(record.LastModifiedMs),
                record.ETag,
                record.Size,
                record.StorageClass));
        }

        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.ListVersions(new S3ListVersionsResult(
                bucket,
                versions,
                listing.CommonPrefixes,
                Prefix: prefix,
                Delimiter: delimiter,
                KeyMarker: keyMarker,
                VersionIdMarker: versionIdMarker,
                NextKeyMarker: listing.NextContinuationToken,
                MaxKeys: maxKeys,
                IsTruncated: listing.IsTruncated)));
    }

    private static async Task PutObjectAsync(OperationScope scope, string bucket, string key)
    {
        var request = scope.Http.Request;

        if (!S3NameValidator.IsValidObjectKey(key))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidArgument,
                "The object key is not valid.");
            return;
        }

        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchBucket,
                "The specified bucket does not exist.");
            return;
        }

        await using var payload = await ReadPayloadAsync(scope);
        if (payload is null)
        {
            return;
        }

        var contentType = request.ContentType;
        if (string.IsNullOrWhiteSpace(contentType))
        {
            contentType = DefaultContentType;
        }

        var storageClass = request.Headers[StorageClassHeader].ToString();
        if (string.IsNullOrWhiteSpace(storageClass))
        {
            storageClass = DefaultStorageClass;
        }

        // Bucket versioning is off, so a re-put replaces the current version. The row keys on
        // (bucket, key, version_id) and every unversioned object uses "null", so the old row has
        // to go before the new one can be inserted.
        var replaced = await scope.Store.FindObjectAsync(
            bucket,
            key,
            versionId: null,
            scope.CancellationToken);
        if (replaced is not null)
        {
            await scope.Store.DeleteObjectVersionAsync(
                bucket,
                key,
                replaced.VersionId,
                scope.CancellationToken);
        }

        var record = new ObjectRecord(
            bucket,
            key,
            VersionId: "null",
            IsLatest: true,
            IsDeleteMarker: false,
            Size: payload.Size,
            ETag: "\"" + payload.Md5Hex + "\"",
            LastModifiedMs: scope.NowMs,
            ContentType: contentType,
            StorageClass: storageClass,
            MetadataJson: CollectMetadata(request),
            OwnerId: scope.Identity.AccessKeyId,
            BlobPath: null);

        var committed = await scope.Objects.PutAsync(record, payload.Content, scope.CancellationToken);

        if (replaced is not null)
        {
            await scope.Objects.DeleteAsync(replaced, scope.CancellationToken);
        }

        var response = scope.Http.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.Headers[HeaderNames.ETag] = committed.ETag;
        foreach (var (algorithm, value) in payload.Checksums)
        {
            response.Headers[S3Checksums.HeaderName(algorithm)] = value;
        }
    }

    private static async Task GetObjectAsync(OperationScope scope, string bucket, string key, bool head)
    {
        if (!S3NameValidator.IsValidObjectKey(key))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidArgument,
                "The object key is not valid.");
            return;
        }

        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                scope.HideMissingObjects ? S3ErrorCodes.AccessDenied : S3ErrorCodes.NoSuchBucket,
                scope.HideMissingObjects
                    ? "Access Denied."
                    : "The specified bucket does not exist.");
            return;
        }

        var record = await scope.Store.FindObjectAsync(bucket, key, versionId: null, scope.CancellationToken);
        if (record is null || record.IsDeleteMarker)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                scope.HideMissingObjects ? S3ErrorCodes.AccessDenied : S3ErrorCodes.NoSuchKey,
                scope.HideMissingObjects
                    ? "Access Denied."
                    : "The specified key does not exist.");
            return;
        }

        var request = scope.Http.Request;
        var response = scope.Http.Response;
        var lastModified = DateTimeOffset.FromUnixTimeMilliseconds(record.LastModifiedMs);
        var lastModifiedSeconds = new DateTimeOffset(
            lastModified.Ticks - (lastModified.Ticks % TimeSpan.TicksPerSecond),
            lastModified.Offset);

        if (PreconditionFailed(request, record.ETag, lastModifiedSeconds))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.PreconditionFailed,
                "At least one of the preconditions you specified did not hold.");
            return;
        }

        if (NotModified(request, record.ETag, lastModifiedSeconds))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            response.Headers[HeaderNames.ETag] = record.ETag;
            response.Headers[HeaderNames.LastModified] = lastModified.ToString("R", CultureInfo.InvariantCulture);
            return;
        }

        var outcome = EvaluateRange(
            request.Headers[HeaderNames.Range].ToString(),
            record.Size,
            out var start,
            out var length);
        if (outcome == RangeOutcome.Unsatisfiable)
        {
            response.Headers[HeaderNames.ContentRange] = $"bytes */{record.Size}";
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidRange,
                "The requested range is not satisfiable.");
            return;
        }

        var partial = outcome == RangeOutcome.Satisfiable;
        var bodyLength = partial ? length : record.Size;

        response.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        response.ContentType = record.ContentType ?? DefaultContentType;
        response.ContentLength = bodyLength;
        response.Headers[HeaderNames.ETag] = record.ETag;
        response.Headers[HeaderNames.LastModified] = lastModified.ToString("R", CultureInfo.InvariantCulture);
        response.Headers[HeaderNames.AcceptRanges] = "bytes";
        if (partial)
        {
            response.Headers[HeaderNames.ContentRange] = $"bytes {start}-{start + length - 1}/{record.Size}";
        }

        WriteMetadataHeaders(response, record.MetadataJson);

        if (head)
        {
            return;
        }

        await using var content = await scope.Objects.GetAsync(record, scope.CancellationToken);
        if (partial && start > 0)
        {
            await SkipAsync(content, start, scope.CancellationToken);
        }

        await CopyAsync(content, response.Body, bodyLength, scope.CancellationToken);
    }

    private static async Task DeleteObjectAsync(OperationScope scope, string bucket, string key)
    {
        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchBucket,
                "The specified bucket does not exist.");
            return;
        }

        var record = await scope.Store.FindObjectAsync(bucket, key, versionId: null, scope.CancellationToken);
        if (record is not null)
        {
            await scope.Store.DeleteObjectVersionAsync(bucket, key, record.VersionId, scope.CancellationToken);
            await scope.Objects.DeleteAsync(record, scope.CancellationToken);
        }

        scope.Http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task DeleteObjectsAsync(OperationScope scope, string bucket)
    {
        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        string body;
        using (var reader = new StreamReader(scope.Http.Request.Body))
        {
            body = await reader.ReadToEndAsync(scope.CancellationToken);
        }

        if (!S3Xml.TryParseDeleteRequest(body, out var request) || request is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.MalformedXML,
                "The XML you provided was not well-formed or did not validate against our published schema.");
            return;
        }

        if (scope.Identity is { IsTemporary: true, PolicyJson: not null })
        {
            foreach (var identifier in request.Objects)
            {
                if (!S3PolicyEvaluator.IsAllowed(
                        "s3:DeleteObject",
                        bucket,
                        identifier.Key,
                        scope.Identity.PolicyJson,
                        parentPolicyJson: null))
                {
                    await WriteErrorAsync(
                        scope.Http,
                        scope.RequestId,
                        S3ErrorCodes.AccessDenied,
                        "Access to this resource is denied by the session policy.");
                    return;
                }
            }
        }

        var deleted = new List<S3DeletedObject>(request.Objects.Count);
        foreach (var identifier in request.Objects)
        {
            var record = await scope.Store.FindObjectAsync(
                bucket,
                identifier.Key,
                identifier.VersionId,
                scope.CancellationToken);

            if (record is not null)
            {
                await scope.Store.DeleteObjectVersionAsync(
                    bucket,
                    identifier.Key,
                    record.VersionId,
                    scope.CancellationToken);
                await scope.Objects.DeleteAsync(record, scope.CancellationToken);
            }

            if (!request.Quiet)
            {
                deleted.Add(new S3DeletedObject(identifier.Key, identifier.VersionId));
            }
        }

        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.DeleteResult(new S3DeleteResult(deleted, [])));
    }

    private static async Task CreateMultipartUploadAsync(OperationScope scope, string bucket, string key)
    {
        var request = scope.Http.Request;

        if (!S3NameValidator.IsValidObjectKey(key))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidArgument,
                "The object key is not valid.");
            return;
        }

        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        var contentType = request.ContentType;
        if (string.IsNullOrWhiteSpace(contentType))
        {
            contentType = DefaultContentType;
        }

        var storageClass = request.Headers[StorageClassHeader].ToString();
        if (string.IsNullOrWhiteSpace(storageClass))
        {
            storageClass = DefaultStorageClass;
        }

        var checksumAlgorithm = ResolveChecksumAlgorithm(request) is { } algorithm
            ? S3Checksums.Name(algorithm)
            : null;

        var upload = await scope.Multipart.CreateAsync(
            bucket,
            key,
            contentType,
            storageClass,
            CollectMetadata(request),
            scope.Identity.AccessKeyId,
            checksumAlgorithm,
            scope.CancellationToken);

        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.InitiateMultipartUpload(
                new S3CreateMultipartUploadResult(bucket, key, upload.UploadId)));
    }

    private static async Task UploadPartAsync(
        OperationScope scope,
        string bucket,
        string key,
        string uploadId,
        int partNumber)
    {
        if (partNumber is < 1 or > 10000)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.InvalidArgument,
                "Part numbers range from 1 to 10000.");
            return;
        }

        var upload = await FindUploadAsync(scope, bucket, key, uploadId);
        if (upload is null)
        {
            return;
        }

        await using var payload = await ReadPayloadAsync(scope);
        if (payload is null)
        {
            return;
        }

        var objectId = XlObjectStore.MultipartObjectId(uploadId);
        var manifest = await scope.Objects.WritePartAsync(
            bucket,
            objectId,
            partNumber,
            payload.Content,
            scope.CancellationToken);

        var etag = "\"" + payload.Md5Hex + "\"";
        await scope.Store.PutMultipartPartAsync(
            new MultipartPartRecord(
                uploadId,
                partNumber,
                etag,
                payload.Size,
                scope.NowMs,
                payload.Checksums.Count > 0
                    ? payload.Checksums.First().Value
                    : null),
            scope.CancellationToken);

        // The manifest is written before the row so a complete never sees a part it cannot read;
        // if the commit fails the part is removed again to keep the two in step.
        if (manifest.PartNumber != partNumber)
        {
            throw new InvalidOperationException("The written part does not match the requested part.");
        }

        scope.Http.Response.StatusCode = StatusCodes.Status200OK;
        scope.Http.Response.Headers[HeaderNames.ETag] = etag;
    }

    private static async Task CompleteMultipartUploadAsync(
        OperationScope scope,
        string bucket,
        string key,
        string uploadId)
    {
        var upload = await FindUploadAsync(scope, bucket, key, uploadId);
        if (upload is null)
        {
            return;
        }

        string body;
        using (var reader = new StreamReader(scope.Http.Request.Body))
        {
            body = await reader.ReadToEndAsync(scope.CancellationToken);
        }

        if (!S3Xml.TryParseCompleteMultipartUpload(body, out var request) || request is null)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.MalformedXML,
                "The XML you provided was not well-formed or did not validate against our published schema.");
            return;
        }

        var requested = new CompletedPartRequest[request.Parts.Count];
        for (var index = 0; index < request.Parts.Count; index++)
        {
            requested[index] = new CompletedPartRequest(
                request.Parts[index].PartNumber,
                request.Parts[index].ETag);
        }

        ObjectRecord committed;
        try
        {
            committed = await scope.Multipart.CompleteAsync(upload, requested, scope.CancellationToken);
        }
        catch (MultipartCompletionException failure)
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                failure.Failure switch
                {
                    MultipartCompletionFailure.NoParts => S3ErrorCodes.MalformedXML,
                    MultipartCompletionFailure.PartOrder => S3ErrorCodes.InvalidPartOrder,
                    _ => S3ErrorCodes.InvalidPart,
                },
                failure.Message);
            return;
        }

        var host = scope.Http.Request.Host.Value ?? string.Empty;
        var location = $"{scope.Http.Request.Scheme}://{host}/{bucket}/{key}";

        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.CompleteMultipartUpload(
                new S3CompleteMultipartUploadResult(location, bucket, key, committed.ETag)));
    }

    private static async Task AbortMultipartUploadAsync(
        OperationScope scope,
        string bucket,
        string key,
        string uploadId)
    {
        if (await FindUploadAsync(scope, bucket, key, uploadId) is not { } upload)
        {
            return;
        }

        await scope.Multipart.AbortAsync(upload, scope.CancellationToken);

        scope.Http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static async Task ListPartsAsync(
        OperationScope scope,
        string bucket,
        string key,
        string uploadId,
        IReadOnlyDictionary<string, string?> query)
    {
        var upload = await FindUploadAsync(scope, bucket, key, uploadId);
        if (upload is null)
        {
            return;
        }

        if (!TryReadCount(query, "max-parts", 1000, out var maxParts, out var error))
        {
            await WriteErrorAsync(scope.Http, scope.RequestId, S3ErrorCodes.InvalidArgument, error);
            return;
        }

        if (!TryReadCount(query, "part-number-marker", 0, out var marker, out error))
        {
            await WriteErrorAsync(scope.Http, scope.RequestId, S3ErrorCodes.InvalidArgument, error);
            return;
        }

        var stored = await scope.Store.ListMultipartPartsAsync(uploadId, scope.CancellationToken);
        var afterMarker = stored.Where(part => part.PartNumber > marker).ToArray();
        var page = afterMarker.Take(maxParts).ToArray();
        var truncated = afterMarker.Length > page.Length;

        var parts = new List<S3MultipartPart>(page.Length);
        foreach (var part in page)
        {
            parts.Add(new S3MultipartPart(
                part.PartNumber,
                DateTimeOffset.FromUnixTimeMilliseconds(part.LastModifiedMs),
                part.ETag,
                part.Size,
                part.Checksum));
        }

        var result = new S3ListPartsResult(
            bucket,
            key,
            uploadId,
            parts,
            PartNumberMarker: marker,
            NextPartNumberMarker: page.Length > 0 ? page[^1].PartNumber : marker,
            MaxParts: maxParts,
            IsTruncated: truncated,
            StorageClass: upload.StorageClass,
            Owner: new S3Owner(upload.OwnerId),
            ChecksumAlgorithm: upload.ChecksumAlgorithm);

        await WriteXmlAsync(scope.Http, StatusCodes.Status200OK, S3Xml.ListParts(result));
    }

    private static async Task ListMultipartUploadsAsync(
        OperationScope scope,
        string bucket,
        IReadOnlyDictionary<string, string?> query)
    {
        if (await scope.Store.FindBucketAsync(bucket, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope);
            return;
        }

        if (!TryReadCount(query, "max-uploads", 1000, out var maxUploads, out var error))
        {
            await WriteErrorAsync(scope.Http, scope.RequestId, S3ErrorCodes.InvalidArgument, error);
            return;
        }

        var prefix = query.GetValueOrDefault("prefix");
        var delimiter = query.GetValueOrDefault("delimiter");
        var keyMarker = query.GetValueOrDefault("key-marker");
        var uploadIdMarker = query.GetValueOrDefault("upload-id-marker");

        var all = await scope.Store.ListMultipartUploadsAsync(
            bucket,
            prefix,
            scope.CancellationToken);

        var uploads = new List<S3MultipartUploadSummary>(all.Count);
        var commonPrefixes = new List<string>();
        var seenPrefixes = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;
        string? nextKeyMarker = null;
        string? nextUploadIdMarker = null;

        foreach (var upload in all)
        {
            if (!IsAfterMarker(upload, keyMarker, uploadIdMarker))
            {
                continue;
            }

            var commonPrefix = CommonPrefixOf(upload.Key, prefix, delimiter);
            if (commonPrefix is not null)
            {
                if (seenPrefixes.Add(commonPrefix))
                {
                    if (uploads.Count + commonPrefixes.Count >= maxUploads)
                    {
                        truncated = true;
                        break;
                    }

                    commonPrefixes.Add(commonPrefix);
                }

                continue;
            }

            if (uploads.Count + commonPrefixes.Count >= maxUploads)
            {
                truncated = true;
                break;
            }

            uploads.Add(new S3MultipartUploadSummary(
                upload.Key,
                upload.UploadId,
                DateTimeOffset.FromUnixTimeMilliseconds(upload.InitiatedAtMs),
                upload.StorageClass,
                new S3Owner(upload.OwnerId)));
            nextKeyMarker = upload.Key;
            nextUploadIdMarker = upload.UploadId;
        }

        var result = new S3ListMultipartUploadsResult(
            bucket,
            uploads,
            commonPrefixes,
            Prefix: prefix,
            Delimiter: delimiter,
            KeyMarker: keyMarker,
            UploadIdMarker: uploadIdMarker,
            NextKeyMarker: truncated ? nextKeyMarker : null,
            NextUploadIdMarker: truncated ? nextUploadIdMarker : null,
            MaxUploads: maxUploads,
            IsTruncated: truncated);

        await WriteXmlAsync(
            scope.Http,
            StatusCodes.Status200OK,
            S3Xml.ListMultipartUploads(result));
    }

    /// <summary>
    /// Resolves the upload of a multipart request. A missing upload, or one whose bucket and key
    /// do not match the request, is a 404 <c>NoSuchUpload</c>; the returned value is
    /// <see langword="null"/> once the error has been written.
    /// </summary>
    private static async Task<MultipartUploadRecord?> FindUploadAsync(
        OperationScope scope,
        string bucket,
        string key,
        string uploadId)
    {
        var upload = await scope.Store.FindMultipartUploadAsync(uploadId, scope.CancellationToken);
        if (upload is null
            || !string.Equals(upload.Bucket, bucket, StringComparison.Ordinal)
            || !string.Equals(upload.Key, key, StringComparison.Ordinal))
        {
            await WriteErrorAsync(
                scope.Http,
                scope.RequestId,
                S3ErrorCodes.NoSuchUpload,
                "The specified multipart upload does not exist.");
            return null;
        }

        return upload;
    }

    private static async Task WriteNoSuchBucketAsync(OperationScope scope)
        => await WriteErrorAsync(
            scope.Http,
            scope.RequestId,
            S3ErrorCodes.NoSuchBucket,
            "The specified bucket does not exist.");

    /// <summary>Parses a non-negative query parameter, capped at 1000 like the AWS defaults.</summary>
    private static bool TryReadCount(
        IReadOnlyDictionary<string, string?> query,
        string name,
        int defaultValue,
        out int value,
        out string error)
    {
        value = defaultValue;
        error = string.Empty;

        if (!query.TryGetValue(name, out var raw) || raw is null)
        {
            return true;
        }

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out value) || value < 0)
        {
            error = $"The {name} parameter must be a non-negative integer.";
            return false;
        }

        if (value > 1000)
        {
            value = 1000;
        }

        return true;
    }

    private static bool IsAfterMarker(
        MultipartUploadRecord upload,
        string? keyMarker,
        string? uploadIdMarker)
    {
        if (string.IsNullOrEmpty(keyMarker))
        {
            return true;
        }

        var byKey = string.CompareOrdinal(upload.Key, keyMarker);
        if (byKey != 0)
        {
            return byKey > 0;
        }

        return !string.IsNullOrEmpty(uploadIdMarker)
            && string.CompareOrdinal(upload.UploadId, uploadIdMarker) > 0;
    }

    private static string? CommonPrefixOf(string key, string? prefix, string? delimiter)
    {
        if (string.IsNullOrEmpty(delimiter))
        {
            return null;
        }

        var start = prefix is null ? 0 : prefix.Length;
        if (start > key.Length)
        {
            return null;
        }

        var index = key.IndexOf(delimiter, start, StringComparison.Ordinal);
        return index < 0 ? null : key[..(index + delimiter.Length)];
    }

    /// <summary>
    /// Spools the request body and validates every declared digest. Returns <see langword="null"/>
    /// after writing the matching error response, so callers only have to test for it.
    /// </summary>
    private static async Task<SpooledPayload?> ReadPayloadAsync(OperationScope scope)
    {
        var request = scope.Http.Request;

        Stream body = request.Body;
        AwsChunkedStream? chunked = null;
        var declaredHash = request.Headers[ContentSha256Header].ToString();

        if (!string.IsNullOrEmpty(declaredHash)
            && AwsChunkedPayloadType.TryParse(declaredHash, out var payloadType))
        {
            var signature = payloadType.IsSigned ? scope.Authentication.ChunkedSignature : null;
            if (payloadType.IsSigned && signature is null)
            {
                await WriteErrorAsync(
                    scope.Http,
                    scope.RequestId,
                    S3ErrorCodes.AccessDenied,
                    "A signed aws-chunked upload requires a header signature with x-amz-date.");
                return null;
            }

            var trailerNames = AwsChunkedStream.ParseTrailerNames(
                request.Headers[S3Checksums.TrailerHeader].ToString());

            chunked = new AwsChunkedStream(
                request.Body,
                payloadType,
                signature,
                AwsChunkedStream.ParseDecodedContentLength(
                    request.Headers[DecodedContentLengthHeader].ToString()),
                payloadType.HasTrailers ? trailerNames : null,
                ResolveChecksumAlgorithm(request));
            body = chunked;
        }

        // A trailer checksum is validated inside the chunked stream; only header-declared
        // checksums have to be compared here.
        var expected = chunked is null ? ReadChecksumHeaders(request) : EmptyChecksums;
        var algorithms = new HashSet<S3ChecksumAlgorithm>(expected.Keys);

        var payload = await SpoolAsync(body, algorithms, scope.CancellationToken);

        var contentMd5 = request.Headers[ContentMd5Header].ToString();
        if (!string.IsNullOrEmpty(contentMd5))
        {
            byte[] declaredMd5;
            try
            {
                declaredMd5 = Convert.FromBase64String(contentMd5);
            }
            catch (FormatException)
            {
                await payload.DisposeAsync();
                await WriteErrorAsync(
                    scope.Http,
                    scope.RequestId,
                    S3ErrorCodes.InvalidDigest,
                    "The Content-MD5 header is not valid base64.");
                return null;
            }

            if (!CryptographicOperations.FixedTimeEquals(declaredMd5, Convert.FromHexString(payload.Md5Hex)))
            {
                await payload.DisposeAsync();
                await WriteErrorAsync(
                    scope.Http,
                    scope.RequestId,
                    S3ErrorCodes.BadDigest,
                    "The Content-MD5 value does not match the payload.");
                return null;
            }
        }

        foreach (var (algorithm, expectedValue) in expected)
        {
            if (!string.Equals(expectedValue, payload.Checksums[algorithm], StringComparison.Ordinal))
            {
                await payload.DisposeAsync();
                await WriteErrorAsync(
                    scope.Http,
                    scope.RequestId,
                    S3ErrorCodes.BadDigest,
                    $"The {S3Checksums.HeaderName(algorithm)} value does not match the payload.");
                return null;
            }
        }

        return payload;
    }

    private static S3ChecksumAlgorithm? ResolveChecksumAlgorithm(HttpRequest request)
    {
        if (S3Checksums.TryParse(request.Headers[S3Checksums.SdkAlgorithmHeader].ToString(), out var algorithm))
        {
            return algorithm;
        }

        if (S3Checksums.TryParseTrailerList(
                request.Headers[S3Checksums.TrailerHeader].ToString(),
                out _,
                out var trailerAlgorithm))
        {
            return trailerAlgorithm;
        }

        return null;
    }

    private static IReadOnlyDictionary<S3ChecksumAlgorithm, string> ReadChecksumHeaders(HttpRequest request)
    {
        Dictionary<S3ChecksumAlgorithm, string>? checksums = null;
        foreach (var header in request.Headers)
        {
            if (header.Key.StartsWith(ChecksumHeaderPrefix, StringComparison.OrdinalIgnoreCase)
                && S3Checksums.TryParse(header.Key, out var algorithm))
            {
                (checksums ??= new Dictionary<S3ChecksumAlgorithm, string>())[algorithm] =
                    header.Value.ToString();
            }
        }

        return checksums ?? EmptyChecksums;
    }

    private static string CollectMetadata(HttpRequest request)
    {
        Dictionary<string, string>? metadata = null;
        foreach (var header in request.Headers)
        {
            if (header.Key.StartsWith(MetadataPrefix, StringComparison.OrdinalIgnoreCase))
            {
                (metadata ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))
                    [header.Key.ToLowerInvariant()] = header.Value.ToString();
            }
        }

        return metadata is null ? "{}" : JsonSerializer.Serialize(metadata);
    }

    private static void WriteMetadataHeaders(HttpResponse response, string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return;
        }

        using var document = JsonDocument.Parse(metadataJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && property.Value.GetString() is { } value)
            {
                response.Headers[property.Name] = value;
            }
        }
    }

    /// <summary>
    /// Splits an <c>x-amz-copy-source</c> header into its bucket and key. The
    /// header is URL-encoded and may start with a slash; an optional
    /// <c>?versionId=</c> suffix is dropped because only the current version
    /// exists.
    /// </summary>
    private static bool TryParseCopySource(string value, out string bucket, out string key)
    {
        bucket = string.Empty;
        key = string.Empty;

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var query = value.IndexOf('?', StringComparison.Ordinal);
        var path = Uri.UnescapeDataString(query >= 0 ? value[..query] : value);
        if (path.StartsWith('/'))
        {
            path = path[1..];
        }

        var separator = path.IndexOf('/', StringComparison.Ordinal);
        if (separator <= 0 || separator == path.Length - 1)
        {
            return false;
        }

        bucket = path[..separator];
        key = path[(separator + 1)..];
        return S3NameValidator.IsValidBucketName(bucket) && S3NameValidator.IsValidObjectKey(key);
    }

    /// <summary>
    /// Evaluates the <c>x-amz-copy-source-if-*</c> headers. They guard the copy
    /// exactly like the <c>If-*</c> headers guard a GET, but the failure is a 412
    /// rather than a 304.
    /// </summary>
    private static bool CopySourcePreconditionFailed(HttpRequest request, ObjectRecord source)
    {
        var lastModified = DateTimeOffset.FromUnixTimeMilliseconds(source.LastModifiedMs);
        var lastModifiedSeconds = new DateTimeOffset(
            lastModified.Ticks - (lastModified.Ticks % TimeSpan.TicksPerSecond),
            lastModified.Offset);

        var ifMatch = request.Headers[CopySourceIfMatchHeader].ToString();
        if (!string.IsNullOrEmpty(ifMatch) && !AnyETagMatches(ifMatch, source.ETag))
        {
            return true;
        }

        var ifNoneMatch = request.Headers[CopySourceIfNoneMatchHeader].ToString();
        if (!string.IsNullOrEmpty(ifNoneMatch) && AnyETagMatches(ifNoneMatch, source.ETag))
        {
            return true;
        }

        if (ParseHttpDate(request.Headers[CopySourceIfModifiedSinceHeader].ToString()) is { } ifModifiedSince
            && lastModifiedSeconds <= ifModifiedSince)
        {
            return true;
        }

        return ParseHttpDate(request.Headers[CopySourceIfUnmodifiedSinceHeader].ToString()) is { } ifUnmodifiedSince
            && lastModifiedSeconds > ifUnmodifiedSince;
    }

    /// <summary>
    /// RFC 7232 precedence: <c>If-Match</c> wins over <c>If-Unmodified-Since</c>; a failed
    /// precondition is a 412.
    /// </summary>
    private static bool PreconditionFailed(HttpRequest request, string etag, DateTimeOffset lastModified)
    {
        var ifMatch = request.Headers[HeaderNames.IfMatch].ToString();
        if (!string.IsNullOrEmpty(ifMatch))
        {
            return !AnyETagMatches(ifMatch, etag);
        }

        var ifUnmodifiedSince = ParseHttpDate(request.Headers[HeaderNames.IfUnmodifiedSince].ToString());
        return ifUnmodifiedSince is { } unmodified && lastModified > unmodified;
    }

    /// <summary>
    /// A matching <c>If-None-Match</c>, or an unchanged <c>If-Modified-Since</c>, turns a read
    /// into a 304. <c>If-None-Match</c> suppresses the date check.
    /// </summary>
    private static bool NotModified(HttpRequest request, string etag, DateTimeOffset lastModified)
    {
        var ifNoneMatch = request.Headers[HeaderNames.IfNoneMatch].ToString();
        if (!string.IsNullOrEmpty(ifNoneMatch))
        {
            return AnyETagMatches(ifNoneMatch, etag);
        }

        var ifModifiedSince = ParseHttpDate(request.Headers[HeaderNames.IfModifiedSince].ToString());
        return ifModifiedSince is { } modified && lastModified <= modified;
    }

    private static DateTimeOffset? ParseHttpDate(string value)
    {
        return !string.IsNullOrEmpty(value)
            && DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)
            ? parsed
            : null;
    }

    private static bool AnyETagMatches(string headerValue, string etag)
    {
        var target = Unquote(etag);
        foreach (var candidate in headerValue.Split(','))
        {
            var value = candidate.Trim();
            if (value == "*")
            {
                return true;
            }

            if (value.StartsWith("W/", StringComparison.Ordinal))
            {
                value = value[2..];
            }

            if (string.Equals(Unquote(value), target, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string Unquote(string value)
    {
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1]
            : value;
    }

    private enum RangeOutcome
    {
        Ignore,
        Satisfiable,
        Unsatisfiable,
    }

    /// <summary>
    /// Parses a single-range <c>Range</c> header. A malformed or multi-range value is ignored so
    /// the whole object is served, which RFC 7233 allows; only a syntactically valid range beyond
    /// the object is unsatisfiable.
    /// </summary>
    private static RangeOutcome EvaluateRange(
        string headerValue,
        long size,
        out long start,
        out long length)
    {
        start = 0;
        length = size;

        const string Prefix = "bytes=";
        if (string.IsNullOrEmpty(headerValue)
            || !headerValue.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return RangeOutcome.Ignore;
        }

        var spec = headerValue[Prefix.Length..].Trim();
        if (spec.IndexOf(',') >= 0)
        {
            return RangeOutcome.Ignore;
        }

        var dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return RangeOutcome.Ignore;
        }

        var startText = spec[..dash].Trim();
        var endText = spec[(dash + 1)..].Trim();

        if (startText.Length == 0)
        {
            if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix)
                || suffix <= 0)
            {
                return RangeOutcome.Ignore;
            }

            if (size == 0)
            {
                return RangeOutcome.Unsatisfiable;
            }

            start = Math.Max(0, size - suffix);
            length = size - start;
            return RangeOutcome.Satisfiable;
        }

        if (!long.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out start))
        {
            return RangeOutcome.Ignore;
        }

        if (start >= size)
        {
            return RangeOutcome.Unsatisfiable;
        }

        long end;
        if (endText.Length == 0)
        {
            end = size - 1;
        }
        else if (!long.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out end)
            || end < start)
        {
            return RangeOutcome.Ignore;
        }

        if (end >= size)
        {
            end = size - 1;
        }

        length = end - start + 1;
        return RangeOutcome.Satisfiable;
    }

    private static async Task SkipAsync(Stream source, long count, CancellationToken cancellationToken)
    {
        if (source.CanSeek)
        {
            source.Seek(count, SeekOrigin.Begin);
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            while (count > 0)
            {
                var read = await source.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)),
                    cancellationToken);
                if (read == 0)
                {
                    return;
                }

                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task CopyAsync(
        Stream source,
        Stream destination,
        long count,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            while (count > 0)
            {
                var read = await source.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(buffer.Length, count)),
                    cancellationToken);
                if (read == 0)
                {
                    return;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                count -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Copies the body into a temporary file while hashing it. The MD5 ETag has to be known
    /// before the manifest and metadata row are committed, and the file keeps the payload off the
    /// heap even for multi-gigabyte uploads.
    /// </summary>
    private static async Task<SpooledPayload> SpoolAsync(
        Stream source,
        IReadOnlyCollection<S3ChecksumAlgorithm> algorithms,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "s3sharp-put-" + Guid.NewGuid().ToString("N") + ".tmp");

        var file = new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        var calculators = new List<S3ChecksumCalculator>(algorithms.Count);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

        try
        {
            foreach (var algorithm in algorithms)
            {
                calculators.Add(S3ChecksumCalculator.Create(algorithm));
            }

            long size = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                md5.AppendData(buffer, 0, read);
                foreach (var calculator in calculators)
                {
                    calculator.Append(buffer.AsSpan(0, read));
                }

                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                size += read;
            }

            var checksums = new Dictionary<S3ChecksumAlgorithm, string>(calculators.Count);
            foreach (var calculator in calculators)
            {
                checksums[calculator.Algorithm] = calculator.ToBase64();
            }

            file.Position = 0;
            return new SpooledPayload(
                file,
                size,
                Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant(),
                checksums);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            foreach (var calculator in calculators)
            {
                calculator.Dispose();
            }
        }
    }

    private sealed class SpooledPayload : IAsyncDisposable
    {
        private readonly FileStream _file;

        public SpooledPayload(
            FileStream file,
            long size,
            string md5Hex,
            IReadOnlyDictionary<S3ChecksumAlgorithm, string> checksums)
        {
            _file = file;
            Size = size;
            Md5Hex = md5Hex;
            Checksums = checksums;
        }

        public Stream Content => _file;

        public long Size { get; }

        public string Md5Hex { get; }

        public IReadOnlyDictionary<S3ChecksumAlgorithm, string> Checksums { get; }

        public ValueTask DisposeAsync() => _file.DisposeAsync();
    }

    /// <summary>What an unsigned request may do on one bucket.</summary>
    private readonly record struct AnonymousGrant(bool IsAllowed, bool CanListBucket);

    /// <summary>Per-request state shared by the operation handlers.</summary>
    /// <param name="HideMissingObjects">
    /// True for an anonymous caller that may not list the bucket: a missing bucket
    /// or key then answers 403 instead of 404, as S3 does, so the caller cannot
    /// tell a absent key from one it has no right to read.
    /// </param>
    private readonly record struct OperationScope(
        HttpContext Http,
        MetadataStore Store,
        XlObjectStore Objects,
        MultipartUploadService Multipart,
        S3AuthenticationResult Authentication,
        string RequestId,
        long NowMs,
        bool HideMissingObjects = false)
    {
        public CancellationToken CancellationToken => Http.RequestAborted;

        public S3Identity Identity => Authentication.Identity!;
    }
}
