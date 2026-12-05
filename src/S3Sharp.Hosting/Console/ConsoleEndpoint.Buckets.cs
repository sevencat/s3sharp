using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting.Console;
using S3Sharp.Protocol.S3.Validation;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// The day-to-day console work: bucket summaries, object browsing, and the
/// deletes an operator expects from a console. Every handler resolves the
/// caller through <see cref="ConsoleScope.RequireRoleAsync"/> first, so no route
/// can leak data to an anonymous request.
/// </summary>
internal sealed partial class ConsoleEndpoint
{
    private const int MaxPageSize = 1000;

    /// <summary>
    /// Upper bound on the objects one summary walks. Counts feed a human
    /// dashboard, so a huge bucket reports its first ten pages rather than
    /// holding the request open for minutes.
    /// </summary>
    private const int MaxScanObjects = 10_000;

    private static readonly string ServerVersion = ResolveVersion();

    private static readonly IReadOnlyDictionary<string, string> EmptyMetadata =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private async Task HandleOverviewAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.ReadOnly) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var buckets = await store.ListBucketsAsync(scope.CancellationToken);
        long objectCount = 0;
        long totalBytes = 0;
        foreach (var bucket in buckets)
        {
            var (count, bytes) = await CountObjectsAsync(store, bucket.Name, scope.CancellationToken);
            objectCount += count;
            totalBytes += bytes;
        }

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new OverviewResponse(buckets.Count, objectCount, totalBytes, ServerVersion));
    }

    private async Task HandleListBucketsAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.ReadOnly) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var buckets = await store.ListBucketsAsync(scope.CancellationToken);
        var summaries = new List<BucketSummaryResponse>(buckets.Count);
        foreach (var bucket in buckets)
        {
            var (count, bytes) = await CountObjectsAsync(store, bucket.Name, scope.CancellationToken);
            summaries.Add(ToSummary(bucket, count, bytes));
        }

        await ConsoleJson.WriteAsync(scope.Context, StatusCodes.Status200OK, summaries);
    }

    private async Task HandleBucketDetailAsync(ConsoleScope scope, string bucketName)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.ReadOnly) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var bucket = await store.FindBucketAsync(bucketName, scope.CancellationToken);
        if (bucket is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var (count, bytes) = await CountObjectsAsync(store, bucket.Name, scope.CancellationToken);
        var policy = await store.FindBucketPolicyAsync(bucket.Name, scope.CancellationToken);
        var rules = await store.ListLifecycleRulesAsync(bucket.Name, scope.CancellationToken);

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new BucketDetailResponse(
                bucket.Name,
                DateTimeOffset.FromUnixTimeMilliseconds(bucket.CreatedAtMs),
                bucket.Versioning,
                bucket.ObjectLockEnabled,
                count,
                bytes,
                PolicyPresent: policy is not null,
                LifecycleRuleCount: rules.Count));
    }

    private async Task HandleCreateBucketAsync(ConsoleScope scope, JsonDocument? body)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var name = ReadString(body, "name");
        if (!S3NameValidator.IsValidBucketName(name))
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.InvalidBucketName,
                    "A bucket name is 3-63 lowercase letters, digits, dots and hyphens."));
            return;
        }

        var bucket = new BucketRecord(
            name!,
            "console:" + scope.User!.Name,
            _time.GetUtcNow().ToUnixTimeMilliseconds(),
            BucketVersioning.Off,
            ObjectLockEnabled: false);

        try
        {
            await store.CreateBucketAsync(bucket, scope.CancellationToken);
        }
        catch (MetadataConflictException)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BucketAlreadyExists,
                    $"The bucket '{name}' already exists."));
            return;
        }

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status201Created,
            ToSummary(bucket, objectCount: 0, totalBytes: 0));
    }

    private async Task HandleDeleteBucketAsync(ConsoleScope scope, string bucketName)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var bucket = await store.FindBucketAsync(bucketName, scope.CancellationToken);
        if (bucket is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        if (QueryFlag(scope.Context.Request, "force"))
        {
            var objects = ObjectsOf(scope);
            if (objects is null)
            {
                await ConsoleJson.WriteErrorAsync(
                    scope.Context,
                    new ConsoleApiError(
                        ConsoleErrorCodes.NotImplemented,
                        "Force deletion needs the object store; this host keeps metadata only."));
                return;
            }

            await ForceDeleteObjectsAsync(store, objects, bucket.Name, scope.CancellationToken);
        }
        else
        {
            var versions = await store.ListObjectVersionsAsync(
                bucket.Name,
                maxKeys: 1,
                cancellationToken: scope.CancellationToken);

            if (versions.Count > 0)
            {
                await ConsoleJson.WriteErrorAsync(
                    scope.Context,
                    new ConsoleApiError(
                        ConsoleErrorCodes.BucketNotEmpty,
                        $"The bucket '{bucket.Name}' still holds objects. Delete them or pass force=true."));
                return;
            }
        }

        try
        {
            await store.DeleteBucketAsync(bucket.Name, scope.CancellationToken);
        }
        catch (MetadataNotFoundException)
        {
            await WriteNoSuchBucketAsync(scope, bucket.Name);
            return;
        }
        catch (MetadataConflictException)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.Conflict,
                    $"The bucket '{bucket.Name}' still holds in-progress multipart uploads."));
            return;
        }

        scope.Context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandleListObjectsAsync(ConsoleScope scope, string bucketName)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.ReadOnly) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var maxKeys = ReadMaxKeys(scope.Context.Request, out var error);
        if (error is not null)
        {
            await ConsoleJson.WriteErrorAsync(scope.Context, error);
            return;
        }

        var request = scope.Context.Request;
        var options = new ListObjectsOptions(
            Prefix: Query(request, "prefix"),
            Delimiter: Query(request, "delimiter"),
            MaxKeys: maxKeys,
            ContinuationToken: Query(request, "continuationToken"),
            StartAfter: Query(request, "startAfter"));

        ObjectListing listing;
        try
        {
            listing = await store.ListObjectsAsync(bucketName, options, scope.CancellationToken);
        }
        catch (MetadataNotFoundException)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }
        catch (MetadataTokenException)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "The continuation token is not valid."));
            return;
        }

        var objects = new List<ObjectSummaryResponse>(listing.Objects.Count);
        foreach (var record in listing.Objects)
        {
            objects.Add(ToObjectSummary(record));
        }

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new ObjectListResponse(objects, listing.CommonPrefixes, listing.IsTruncated, listing.NextContinuationToken));
    }

    private async Task HandleObjectDetailAsync(ConsoleScope scope, string bucketName)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.ReadOnly) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var key = Query(scope.Context.Request, "key");
        if (string.IsNullOrEmpty(key))
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(ConsoleErrorCodes.BadRequest, "The key query parameter is required."));
            return;
        }

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var versionId = Query(scope.Context.Request, "versionId");
        var record = await store.FindObjectAsync(bucketName, key, versionId, scope.CancellationToken);
        if (record is null)
        {
            await WriteNoSuchKeyAsync(scope, key);
            return;
        }

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new ObjectDetailResponse(
                record.Key,
                record.VersionId,
                record.IsLatest,
                record.IsDeleteMarker,
                record.Size,
                TrimETag(record.ETag),
                record.ContentType,
                DateTimeOffset.FromUnixTimeMilliseconds(record.LastModifiedMs),
                record.StorageClass,
                ParseMetadata(record.MetadataJson),
                record.OwnerId,
                record.BlobPath));
    }

    private async Task HandleListVersionsAsync(ConsoleScope scope, string bucketName)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.ReadOnly) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var maxKeys = ReadMaxKeys(scope.Context.Request, out var error);
        if (error is not null)
        {
            await ConsoleJson.WriteErrorAsync(scope.Context, error);
            return;
        }

        IReadOnlyList<ObjectRecord> records;
        try
        {
            records = await store.ListObjectVersionsAsync(
                bucketName,
                Query(scope.Context.Request, "prefix"),
                maxKeys,
                scope.CancellationToken);
        }
        catch (MetadataNotFoundException)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var versions = new List<VersionSummaryResponse>(records.Count);
        foreach (var record in records)
        {
            versions.Add(new VersionSummaryResponse(
                record.Key,
                record.VersionId,
                record.IsLatest,
                record.IsDeleteMarker,
                record.Size,
                TrimETag(record.ETag),
                DateTimeOffset.FromUnixTimeMilliseconds(record.LastModifiedMs),
                record.StorageClass));
        }

        await ConsoleJson.WriteAsync(scope.Context, StatusCodes.Status200OK, new VersionListResponse(versions));
    }

    private async Task HandleDeleteObjectAsync(ConsoleScope scope, string bucketName)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var key = Query(scope.Context.Request, "key");
        if (string.IsNullOrEmpty(key))
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(ConsoleErrorCodes.BadRequest, "The key query parameter is required."));
            return;
        }

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var versionId = Query(scope.Context.Request, "versionId");
        var record = await store.FindObjectAsync(bucketName, key, versionId, scope.CancellationToken);
        if (record is null)
        {
            await WriteNoSuchKeyAsync(scope, key);
            return;
        }

        var objects = ObjectsOf(scope);
        if (record.BlobPath is not null && objects is null)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.NotImplemented,
                    "Deleting a stored blob needs the object store; this host keeps metadata only."));
            return;
        }

        var removed = await store.DeleteObjectVersionAsync(
            bucketName,
            record.Key,
            record.VersionId,
            scope.CancellationToken);

        if (!removed)
        {
            await WriteNoSuchKeyAsync(scope, record.Key);
            return;
        }

        if (record.BlobPath is not null)
        {
            await objects!.DeleteAsync(record, scope.CancellationToken);
        }

        scope.Context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandleBatchDeleteAsync(ConsoleScope scope, string bucketName, JsonDocument? body)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var keys = ReadStringArray(body, "keys");
        if (keys is null || keys.Length == 0)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "The body must contain a non-empty keys array."));
            return;
        }

        if (keys.Length > MaxPageSize)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    $"A batch delete accepts at most {MaxPageSize} keys."));
            return;
        }

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var objects = ObjectsOf(scope);
        var deleted = new List<string>(keys.Length);
        var errors = new List<BatchDeleteError>();

        foreach (var key in keys)
        {
            scope.CancellationToken.ThrowIfCancellationRequested();

            if (!S3NameValidator.IsValidObjectKey(key))
            {
                errors.Add(new BatchDeleteError(key, ConsoleErrorCodes.BadRequest));
                continue;
            }

            var record = await store.FindObjectAsync(bucketName, key, versionId: null, scope.CancellationToken);
            if (record is null)
            {
                errors.Add(new BatchDeleteError(key, ConsoleErrorCodes.NoSuchKey));
                continue;
            }

            if (record.BlobPath is not null && objects is null)
            {
                errors.Add(new BatchDeleteError(key, ConsoleErrorCodes.NotImplemented));
                continue;
            }

            try
            {
                if (!await store.DeleteObjectVersionAsync(
                        bucketName,
                        record.Key,
                        record.VersionId,
                        scope.CancellationToken))
                {
                    errors.Add(new BatchDeleteError(key, ConsoleErrorCodes.NoSuchKey));
                    continue;
                }

                if (record.BlobPath is not null)
                {
                    await objects!.DeleteAsync(record, scope.CancellationToken);
                }

                deleted.Add(key);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(
                    exception,
                    "Could not delete '{Key}' from '{Bucket}' during a console batch delete.",
                    key,
                    bucketName);
                errors.Add(new BatchDeleteError(key, ConsoleErrorCodes.InternalError));
            }
        }

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new BatchDeleteResponse(deleted, errors));
    }

    /// <summary>
    /// Removes every version row of a bucket in pages, dropping the backing blob
    /// of each non-marker version on the way. Rows go first so an interrupted
    /// sweep never leaves a row pointing at a deleted payload; an orphaned blob
    /// without a row is invisible and collected by the repair pass.
    /// </summary>
    private static async Task ForceDeleteObjectsAsync(
        IMetadataStore store,
        XlObjectStore objects,
        string bucket,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var versions = await store.ListObjectVersionsAsync(
                bucket,
                maxKeys: MaxPageSize,
                cancellationToken: cancellationToken);

            if (versions.Count == 0)
            {
                return;
            }

            var removed = 0;
            foreach (var record in versions)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!await store.DeleteObjectVersionAsync(
                        bucket,
                        record.Key,
                        record.VersionId,
                        cancellationToken))
                {
                    continue;
                }

                removed++;
                if (record.BlobPath is not null)
                {
                    await objects.DeleteAsync(record, cancellationToken);
                }
            }

            if (removed == 0)
            {
                throw new InvalidOperationException(
                    $"Could not remove any object version of bucket '{bucket}'.");
            }
        }
    }

    private static async Task<(long Count, long Bytes)> CountObjectsAsync(
        IMetadataStore store,
        string bucket,
        CancellationToken cancellationToken)
    {
        long count = 0;
        long bytes = 0;
        string? token = null;

        while (count < MaxScanObjects)
        {
            var page = await store.ListObjectsAsync(
                bucket,
                new ListObjectsOptions(MaxKeys: MaxPageSize, ContinuationToken: token),
                cancellationToken);

            foreach (var record in page.Objects)
            {
                count++;
                bytes += record.Size;
            }

            if (!page.IsTruncated || page.NextContinuationToken is null)
            {
                break;
            }

            token = page.NextContinuationToken;
        }

        return (count, bytes);
    }

    private static BucketSummaryResponse ToSummary(BucketRecord bucket, long objectCount, long totalBytes) =>
        new(
            bucket.Name,
            DateTimeOffset.FromUnixTimeMilliseconds(bucket.CreatedAtMs),
            bucket.Versioning,
            bucket.ObjectLockEnabled,
            objectCount,
            totalBytes);

    private static ObjectSummaryResponse ToObjectSummary(ObjectRecord record) =>
        new(
            record.Key,
            record.Size,
            TrimETag(record.ETag),
            DateTimeOffset.FromUnixTimeMilliseconds(record.LastModifiedMs),
            record.StorageClass);

    /// <summary>The console shows the ETag without the quotes S3 XML requires.</summary>
    private static string TrimETag(string etag) => etag.Trim('"');

    private static IReadOnlyDictionary<string, string> ParseMetadata(string metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return EmptyMetadata;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson) ?? EmptyMetadata;
        }
        catch (JsonException)
        {
            return EmptyMetadata;
        }
    }

    private static string ResolveVersion()
    {
        var assembly = typeof(ConsoleEndpoint).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0";
    }

    private IMetadataStore? StoreOf(ConsoleScope scope) =>
        scope.Context.RequestServices.GetService<IMetadataStore>();

    private static XlObjectStore? ObjectsOf(ConsoleScope scope) =>
        scope.Context.RequestServices.GetService<XlObjectStore>();

    private static Task WriteNoStoreAsync(ConsoleScope scope) =>
        ConsoleJson.WriteErrorAsync(
            scope.Context,
            new ConsoleApiError(
                ConsoleErrorCodes.ConsoleNotConfigured,
                "This console has no metadata store attached."));

    private static Task WriteNoSuchBucketAsync(ConsoleScope scope, string bucket) =>
        ConsoleJson.WriteErrorAsync(
            scope.Context,
            new ConsoleApiError(ConsoleErrorCodes.NoSuchBucket, $"The bucket '{bucket}' does not exist."));

    private static Task WriteNoSuchKeyAsync(ConsoleScope scope, string key) =>
        ConsoleJson.WriteErrorAsync(
            scope.Context,
            new ConsoleApiError(ConsoleErrorCodes.NoSuchKey, $"The object '{key}' does not exist."));

    private static string? Query(HttpRequest request, string name) =>
        request.Query.TryGetValue(name, out var value) ? value.ToString() : null;

    private static bool QueryFlag(HttpRequest request, string name)
    {
        var raw = Query(request, name);
        return raw is not null
            && (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw == "1");
    }

    private static int ReadMaxKeys(HttpRequest request, out ConsoleApiError? error)
    {
        error = null;
        var raw = Query(request, "maxKeys");
        if (string.IsNullOrEmpty(raw))
        {
            return MaxPageSize;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            error = new ConsoleApiError(ConsoleErrorCodes.BadRequest, "maxKeys must be an integer.");
            return MaxPageSize;
        }

        return Math.Clamp(value, 1, MaxPageSize);
    }

    private static string[]? ReadStringArray(JsonDocument? body, string name)
    {
        if (body is null || body.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in body.RootElement.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var values = new List<string>();
            foreach (var item in property.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                values.Add(item.GetString()!);
            }

            return values.ToArray();
        }

        return null;
    }

    private sealed record OverviewResponse(
        int BucketCount,
        long ObjectCount,
        long TotalBytes,
        string Version);

    private sealed record BucketSummaryResponse(
        string Name,
        DateTimeOffset CreatedAt,
        BucketVersioning Versioning,
        bool ObjectLockEnabled,
        long ObjectCount,
        long TotalBytes);

    private sealed record BucketDetailResponse(
        string Name,
        DateTimeOffset CreatedAt,
        BucketVersioning Versioning,
        bool ObjectLockEnabled,
        long ObjectCount,
        long TotalBytes,
        bool PolicyPresent,
        int LifecycleRuleCount);

    private sealed record ObjectSummaryResponse(
        string Key,
        long Size,
        [property: JsonPropertyName("etag")] string ETag,
        DateTimeOffset LastModified,
        string StorageClass);

    private sealed record ObjectListResponse(
        IReadOnlyList<ObjectSummaryResponse> Objects,
        IReadOnlyList<string> CommonPrefixes,
        bool IsTruncated,
        string? NextContinuationToken);

    private sealed record ObjectDetailResponse(
        string Key,
        string VersionId,
        bool IsLatest,
        bool IsDeleteMarker,
        long Size,
        [property: JsonPropertyName("etag")] string ETag,
        string? ContentType,
        DateTimeOffset LastModified,
        string StorageClass,
        IReadOnlyDictionary<string, string> Metadata,
        string OwnerId,
        string? BlobPath);

    private sealed record VersionSummaryResponse(
        string Key,
        string VersionId,
        bool IsLatest,
        bool IsDeleteMarker,
        long Size,
        [property: JsonPropertyName("etag")] string ETag,
        DateTimeOffset LastModified,
        string StorageClass);

    private sealed record VersionListResponse(IReadOnlyList<VersionSummaryResponse> Versions);

    private sealed record BatchDeleteResponse(
        IReadOnlyList<string> Deleted,
        IReadOnlyList<BatchDeleteError> Errors);

    private sealed record BatchDeleteError(string Key, string Code);
}
