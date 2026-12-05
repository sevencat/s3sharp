using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting.Console;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// The read-only operations surface: dashboard aggregates, a health summary,
/// the non-secret part of the server options, and the audit timeline. Every
/// route here is a GET and needs at least the auditor role, so an operator can
/// look but a read-only account cannot.
/// </summary>
internal sealed partial class ConsoleEndpoint
{
    private const int MaxAuditPageSize = 1000;
    private const int DefaultAuditPageSize = 100;

    /// <summary>The one class this build treats as meaningful; anything else is pass-through.</summary>
    private const string StandardStorageClass = "STANDARD";

    /// <summary>Rows one <c>audit/verify</c> call walks before it reports a partial check.</summary>
    private const int MaxAuditVerifyEvents = 10_000;

    private async Task HandleDashboardStatsAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Auditor) is null)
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
        long versionCount = 0;
        long deleteMarkerCount = 0;
        var versionsTruncated = false;
        var bucketsWithPolicy = 0;
        var bucketsWithLifecycle = 0;
        var inProgressUploads = 0;
        var classes = new Dictionary<string, ClassTally>(StringComparer.OrdinalIgnoreCase);
        var usage = new List<BucketUsageResponse>(buckets.Count);

        foreach (var bucket in buckets)
        {
            scope.CancellationToken.ThrowIfCancellationRequested();

            var (count, bytes, byClass) = await ScanObjectsAsync(store, bucket.Name, scope.CancellationToken);
            objectCount += count;
            totalBytes += bytes;
            usage.Add(new BucketUsageResponse(bucket.Name, count, bytes));

            foreach (var (name, tally) in byClass)
            {
                classes[name] = classes.TryGetValue(name, out var existing)
                    ? existing.Add(tally)
                    : tally;
            }

            var versions = await store.ListObjectVersionsAsync(
                bucket.Name,
                maxKeys: MaxAuditPageSize,
                cancellationToken: scope.CancellationToken);
            versionCount += versions.Count;
            deleteMarkerCount += versions.Count(static record => record.IsDeleteMarker);
            versionsTruncated |= versions.Count >= MaxAuditPageSize;

            if (await store.FindBucketPolicyAsync(bucket.Name, scope.CancellationToken) is not null)
            {
                bucketsWithPolicy++;
            }

            var rules = await store.ListLifecycleRulesAsync(bucket.Name, scope.CancellationToken);
            if (rules.Count > 0)
            {
                bucketsWithLifecycle++;
            }

            var uploads = await store.ListMultipartUploadsAsync(bucket.Name, cancellationToken: scope.CancellationToken);
            inProgressUploads += uploads.Count;
        }

        var largest = usage
            .OrderByDescending(static item => item.TotalBytes)
            .ThenBy(static item => item.Name, StringComparer.Ordinal)
            .Take(5)
            .ToArray();

        var storageClasses = classes
            .OrderByDescending(static pair => pair.Value.Bytes)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => new StorageClassUsageResponse(pair.Key, pair.Value.Count, pair.Value.Bytes))
            .ToArray();

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new DashboardStatsResponse(
                buckets.Count,
                objectCount,
                totalBytes,
                versionCount,
                versionsTruncated,
                deleteMarkerCount,
                bucketsWithPolicy,
                bucketsWithLifecycle,
                inProgressUploads,
                storageClasses,
                largest,
                ServerVersion,
                _time.GetUtcNow()));
    }

    private async Task HandleStorageClassesAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Auditor) is null)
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
        var classes = new Dictionary<string, ClassTally>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;

        foreach (var bucket in buckets)
        {
            scope.CancellationToken.ThrowIfCancellationRequested();

            var (count, _, byClass) = await ScanObjectsAsync(store, bucket.Name, scope.CancellationToken);
            truncated |= count >= MaxScanObjects;

            foreach (var (name, tally) in byClass)
            {
                classes[name] = classes.TryGetValue(name, out var existing)
                    ? existing.Add(tally)
                    : tally;
            }
        }

        var rows = classes
            .OrderByDescending(static pair => pair.Value.Bytes)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => new StorageClassUsageResponse(pair.Key, pair.Value.Count, pair.Value.Bytes))
            .ToArray();

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new StorageClassesResponse(
                StandardStorageClass,
                TieringSupported: false,
                "Storage classes are recorded from the client header and stored verbatim; this build keeps every payload on local disks and never tiers.",
                rows,
                truncated));
    }

    private async Task HandleHealthAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Auditor) is null)
        {
            return;
        }

        var checks = new List<HealthCheckResponse>();

        var store = StoreOf(scope);
        if (store is null)
        {
            checks.Add(new HealthCheckResponse("metadata", "degraded", "No metadata store is attached."));
        }
        else
        {
            try
            {
                var buckets = await store.ListBucketsAsync(scope.CancellationToken);
                checks.Add(new HealthCheckResponse("metadata", "ok", $"{buckets.Count} buckets readable."));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "The console health check could not read the metadata store.");
                checks.Add(new HealthCheckResponse("metadata", "down", exception.Message));
            }
        }

        var adminUi = scope.Context.RequestServices.GetService<AdminUi>();
        if (adminUi is null)
        {
            checks.Add(new HealthCheckResponse("console-ui", "degraded", "The admin UI service is not registered."));
        }
        else
        {
            checks.Add(new HealthCheckResponse(
                "console-ui",
                adminUi.IsAvailable ? "ok" : "degraded",
                adminUi.IsAvailable ? "The embedded document is present." : "The build has no embedded document."));
        }

        var status = checks.Any(static check => check.Status == "down")
            ? "unhealthy"
            : checks.Any(static check => check.Status == "degraded")
                ? "degraded"
                : "healthy";

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new HealthResponse(status, _time.GetUtcNow(), ServerVersion, checks));
    }

    private async Task HandleSettingsAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Auditor) is null)
        {
            return;
        }

        var adminUi = scope.Context.RequestServices.GetService<AdminUi>();

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new SettingsResponse(
                ServerVersion,
                _time.GetUtcNow(),
                new AdminUiSettings(_options.AdminUiPath, adminUi?.IsAvailable ?? false),
                new ConsoleSettings(
                    _options.ConsolePath,
                    _options.ConsoleSessionHours,
                    _options.ConsoleLoginMaxAttempts,
                    (int)Math.Round(_options.ConsoleLoginLockout.TotalSeconds, MidpointRounding.AwayFromZero),
                    _options.ConsolePublicOrigin),
                _options.ReservedPathPrefixes.ToArray()));
    }

    private async Task HandleAuditAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Auditor) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var limit = ReadBoundedInt(scope.Context.Request, "limit", DefaultAuditPageSize, 1, MaxAuditPageSize);
        var beforeMs = ReadLong(scope.Context.Request, "beforeMs");
        var beforeId = ReadLong(scope.Context.Request, "beforeId");

        var rows = await store.ListAuditEventsDescendingAsync(
            beforeMs ?? long.MaxValue,
            beforeId ?? long.MaxValue,
            limit + 1,
            scope.CancellationToken);

        var hasMore = rows.Count > limit;
        var page = hasMore ? rows.Take(limit).ToArray() : rows;

        var events = page.Select(ToAuditResponse).ToArray();
        var last = page.Count > 0 ? page[^1] : null;

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new AuditPageResponse(
                events,
                hasMore ? last!.OccurredAtMs : null,
                hasMore ? last!.Id : null,
                hasMore));
    }

    /// <summary>
    /// Walks the timeline newest first and reports the first structural problem it finds. Rows are
    /// not hash-chained, so this is a consistency check (id and timestamp order, status range,
    /// detail JSON shape), not tamper evidence.
    /// </summary>
    private async Task HandleAuditVerifyAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Auditor) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        if (store is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        long beforeMs = long.MaxValue;
        long beforeId = long.MaxValue;
        long? previousMs = null;
        long? previousId = null;
        long? newestId = null;
        long? oldestId = null;
        long? newestMs = null;
        long? oldestMs = null;
        var checkedEvents = 0;
        var invalid = 0;
        var truncated = false;

        while (checkedEvents < MaxAuditVerifyEvents)
        {
            var remaining = Math.Min(500, MaxAuditVerifyEvents - checkedEvents);
            var rows = await store.ListAuditEventsDescendingAsync(
                beforeMs,
                beforeId,
                remaining,
                scope.CancellationToken);

            if (rows.Count == 0)
            {
                break;
            }

            foreach (var row in rows)
            {
                checkedEvents++;
                newestId ??= row.Id;
                newestMs ??= row.OccurredAtMs;
                oldestId = row.Id;
                oldestMs = row.OccurredAtMs;

                if (previousMs is not null && row.OccurredAtMs > previousMs.Value)
                {
                    invalid++;
                }
                else if (previousMs == row.OccurredAtMs
                    && previousId is not null
                    && row.Id >= previousId.Value)
                {
                    invalid++;
                }

                if (row.StatusCode is < 100 or > 599)
                {
                    invalid++;
                }

                if (!IsValidDetailJson(row.DetailJson))
                {
                    invalid++;
                }

                previousMs = row.OccurredAtMs;
                previousId = row.Id;
            }

            var last = rows[^1];
            beforeMs = last.OccurredAtMs;
            beforeId = last.Id ?? long.MaxValue;

            if (rows.Count < remaining)
            {
                break;
            }
        }

        truncated = checkedEvents >= MaxAuditVerifyEvents;

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new AuditVerifyResponse(
                checkedEvents == 0 ? "empty" : invalid == 0 ? "ok" : "issues",
                checkedEvents,
                invalid,
                oldestId,
                newestId,
                oldestMs is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(oldestMs.Value),
                newestMs is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(newestMs.Value),
                truncated,
                "Rows are checked for id and timestamp order, status-code range and JSON detail shape. They are not hash-chained, so this cannot detect a deliberate rewrite."));
    }

    private static async Task<(long Count, long Bytes, Dictionary<string, ClassTally> Classes)> ScanObjectsAsync(
        IMetadataStore store,
        string bucket,
        CancellationToken cancellationToken)
    {
        long count = 0;
        long bytes = 0;
        var classes = new Dictionary<string, ClassTally>(StringComparer.OrdinalIgnoreCase);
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
                var name = string.IsNullOrEmpty(record.StorageClass) ? StandardStorageClass : record.StorageClass;
                classes[name] = classes.TryGetValue(name, out var tally)
                    ? tally.Add(new ClassTally(1, record.Size))
                    : new ClassTally(1, record.Size);
            }

            if (!page.IsTruncated || page.NextContinuationToken is null)
            {
                break;
            }

            token = page.NextContinuationToken;
        }

        return (count, bytes, classes);
    }

    private static AuditEventResponse ToAuditResponse(AuditEventRecord row) =>
        new(
            row.Id ?? 0,
            DateTimeOffset.FromUnixTimeMilliseconds(row.OccurredAtMs),
            row.Actor,
            row.Action,
            row.Bucket,
            row.Key,
            row.StatusCode,
            row.RemoteAddress,
            row.DetailJson);

    private static bool IsValidDetailJson(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return true;
        }

        try
        {
            using var _ = JsonDocument.Parse(detail);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static long? ReadLong(HttpRequest request, string name)
    {
        var raw = Query(request, name);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static int ReadBoundedInt(HttpRequest request, string name, int fallback, int min, int max)
    {
        var raw = Query(request, name);
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            return fallback;
        }

        return Math.Clamp(value, min, max);
    }

    private readonly record struct ClassTally(long Count, long Bytes)
    {
        public ClassTally Add(ClassTally other) => new(Count + other.Count, Bytes + other.Bytes);
    }

    private sealed record DashboardStatsResponse(
        int BucketCount,
        long ObjectCount,
        long TotalBytes,
        long VersionCount,
        bool VersionsTruncated,
        long DeleteMarkerCount,
        int BucketsWithPolicy,
        int BucketsWithLifecycle,
        int InProgressUploads,
        IReadOnlyList<StorageClassUsageResponse> StorageClasses,
        IReadOnlyList<BucketUsageResponse> LargestBuckets,
        string Version,
        DateTimeOffset GeneratedAt);

    private sealed record BucketUsageResponse(string Name, long ObjectCount, long TotalBytes);

    private sealed record StorageClassUsageResponse(string Name, long ObjectCount, long TotalBytes);

    private sealed record StorageClassesResponse(
        string DefaultClass,
        bool TieringSupported,
        string Note,
        IReadOnlyList<StorageClassUsageResponse> Classes,
        bool Truncated);

    private sealed record HealthResponse(
        string Status,
        DateTimeOffset GeneratedAt,
        string Version,
        IReadOnlyList<HealthCheckResponse> Checks);

    private sealed record HealthCheckResponse(string Name, string Status, string Detail);

    private sealed record SettingsResponse(
        string Version,
        DateTimeOffset GeneratedAt,
        AdminUiSettings AdminUi,
        ConsoleSettings Console,
        IReadOnlyList<string> ReservedPathPrefixes);

    private sealed record AdminUiSettings(string Path, bool Embedded);

    private sealed record ConsoleSettings(
        string Path,
        int SessionHours,
        int LoginMaxAttempts,
        int LoginLockoutSeconds,
        string? PublicOrigin);

    private sealed record AuditPageResponse(
        IReadOnlyList<AuditEventResponse> Events,
        long? NextBeforeMs,
        long? NextBeforeId,
        bool HasMore);

    private sealed record AuditEventResponse(
        long Id,
        DateTimeOffset OccurredAt,
        string? Actor,
        string Action,
        string? Bucket,
        string? Key,
        int? StatusCode,
        string? RemoteAddress,
        string? DetailJson);

    private sealed record AuditVerifyResponse(
        string Status,
        int CheckedEvents,
        int InvalidEvents,
        long? OldestId,
        long? NewestId,
        DateTimeOffset? OldestAt,
        DateTimeOffset? NewestAt,
        bool Truncated,
        string Note);
}
