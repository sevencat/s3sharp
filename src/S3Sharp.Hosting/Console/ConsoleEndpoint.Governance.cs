using System.Text.Json;
using System.Text.Json.Serialization;
using S3Sharp.Hosting.Console;
using S3Sharp.Protocol.S3.Policies;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Bucket governance the console edits directly: the bucket policy, the
/// lifecycle rule set, and an honest read-only view of versioning. Writes need
/// <see cref="ConsoleRole.Operator"/> and reads need <see cref="ConsoleRole.ReadOnly"/>.
/// </summary>
internal sealed partial class ConsoleEndpoint
{
    private async Task HandleGetPolicyAsync(ConsoleScope scope, string bucketName)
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

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var policy = await store.FindBucketPolicyAsync(bucketName, scope.CancellationToken);
        if (policy is null)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.NoSuchBucketPolicy,
                    $"The bucket '{bucketName}' has no policy."));
            return;
        }

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new BucketPolicyResponse(policy.Document));
    }

    private async Task HandlePutPolicyAsync(ConsoleScope scope, string bucketName, JsonDocument? body)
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

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var document = ReadString(body, "document");
        if (document is null)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "The body must contain a document string."));
            return;
        }

        if (!S3Policy.TryParse(document, out _, out var parseError))
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.MalformedPolicy,
                    parseError ?? "The policy document could not be parsed."));
            return;
        }

        var record = new BucketPolicyRecord(
            bucketName,
            document,
            _time.GetUtcNow().ToUnixTimeMilliseconds());

        try
        {
            await store.PutBucketPolicyAsync(record, scope.CancellationToken);
        }
        catch (MetadataNotFoundException)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        // Echo what the store kept, so a client can trust the document it reads
        // back is the one that was persisted.
        var stored = await store.FindBucketPolicyAsync(bucketName, scope.CancellationToken);
        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new BucketPolicyResponse(stored?.Document ?? document));
    }

    private async Task HandleDeletePolicyAsync(ConsoleScope scope, string bucketName)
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

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        await store.DeleteBucketPolicyAsync(bucketName, scope.CancellationToken);
        scope.Context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandleGetLifecycleAsync(ConsoleScope scope, string bucketName)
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

        IReadOnlyList<LifecycleRuleRecord> rules;
        try
        {
            rules = await store.ListLifecycleRulesAsync(bucketName, scope.CancellationToken);
        }
        catch (MetadataNotFoundException)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new LifecycleResponse(rules.Select(ToLifecycleResponse).ToArray()));
    }

    private async Task HandlePutLifecycleAsync(ConsoleScope scope, string bucketName, JsonDocument? body)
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

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        if (!TryReadLifecycleRules(body, bucketName, out var rules, out var error))
        {
            await ConsoleJson.WriteErrorAsync(scope.Context, error);
            return;
        }

        try
        {
            await store.ReplaceLifecycleRulesAsync(bucketName, rules, scope.CancellationToken);
        }
        catch (MetadataNotFoundException)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var stored = await store.ListLifecycleRulesAsync(bucketName, scope.CancellationToken);
        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new LifecycleResponse(stored.Select(ToLifecycleResponse).ToArray()));
    }

    private async Task HandleDeleteLifecycleAsync(ConsoleScope scope, string bucketName)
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

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        try
        {
            await store.ReplaceLifecycleRulesAsync(
                bucketName,
                Array.Empty<LifecycleRuleRecord>(),
                scope.CancellationToken);
        }
        catch (MetadataNotFoundException)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        scope.Context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandleGetVersioningAsync(ConsoleScope scope, string bucketName)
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

        // The data plane stores every object as version "null" and has no
        // ?versioning subresource, so a console toggle would silently do
        // nothing. Report the stored state and say plainly that it is inert.
        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new VersioningResponse(bucket.Versioning.ToString(), DataPlaneApplies: false));
    }

    /// <summary>
    /// Reads the full replacement set. Ids must be unique and non-empty,
    /// <c>enabled</c> must be explicit, and <c>expirationDays</c> is either null
    /// or positive. A rule without its own <c>document</c> keeps its submitted
    /// JSON as the stored document.
    /// </summary>
    private bool TryReadLifecycleRules(
        JsonDocument? body,
        string bucket,
        out IReadOnlyList<LifecycleRuleRecord> rules,
        out ConsoleApiError error)
    {
        var parsed = new List<LifecycleRuleRecord>();
        rules = parsed;

        if (body is null
            || body.RootElement.ValueKind != JsonValueKind.Object
            || !TryFindProperty(body.RootElement, "rules", out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            error = InvalidRules("The body must contain a rules array.");
            return false;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var updatedAtMs = _time.GetUtcNow().ToUnixTimeMilliseconds();

        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                error = InvalidRules("Every lifecycle rule must be a JSON object.");
                return false;
            }

            if (!TryFindProperty(element, "id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                error = InvalidRules("Every lifecycle rule needs a non-empty id.");
                return false;
            }

            var id = idElement.GetString()!;
            if (!ids.Add(id))
            {
                error = InvalidRules($"The lifecycle rule id '{id}' is repeated.");
                return false;
            }

            if (!TryFindProperty(element, "enabled", out var enabledElement)
                || enabledElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                error = InvalidRules($"The lifecycle rule '{id}' needs an explicit boolean enabled.");
                return false;
            }

            var prefix = string.Empty;
            if (TryFindProperty(element, "prefix", out var prefixElement))
            {
                if (prefixElement.ValueKind != JsonValueKind.String)
                {
                    error = InvalidRules($"The lifecycle rule '{id}' has a prefix that is not a string.");
                    return false;
                }

                prefix = prefixElement.GetString()!;
            }

            int? expirationDays = null;
            if (TryFindProperty(element, "expirationDays", out var expirationElement)
                && expirationElement.ValueKind != JsonValueKind.Null)
            {
                if (expirationElement.ValueKind != JsonValueKind.Number
                    || !expirationElement.TryGetInt32(out var days)
                    || days <= 0)
                {
                    error = InvalidRules(
                        $"The lifecycle rule '{id}' needs expirationDays to be null or a positive integer.");
                    return false;
                }

                expirationDays = days;
            }

            var document = element.GetRawText();
            if (TryFindProperty(element, "document", out var documentElement))
            {
                if (documentElement.ValueKind != JsonValueKind.String)
                {
                    error = InvalidRules($"The lifecycle rule '{id}' has a document that is not a string.");
                    return false;
                }

                document = documentElement.GetString()!;
            }

            parsed.Add(new LifecycleRuleRecord(
                bucket,
                id,
                enabledElement.GetBoolean(),
                prefix,
                expirationDays,
                document,
                updatedAtMs));
        }

        error = null!;
        return true;
    }

    private static ConsoleApiError InvalidRules(string message) =>
        new(ConsoleErrorCodes.BadRequest, message);

    private static bool TryFindProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static LifecycleRuleResponse ToLifecycleResponse(LifecycleRuleRecord rule) =>
        new(rule.RuleId, rule.Enabled, rule.FilterPrefix, rule.ExpirationDays, rule.Document);

    private sealed record BucketPolicyResponse(string Document);

    private sealed record LifecycleRuleResponse(
        string Id,
        bool Enabled,
        string Prefix,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? ExpirationDays,
        string Document);

    private sealed record LifecycleResponse(IReadOnlyList<LifecycleRuleResponse> Rules);

    private sealed record VersioningResponse(string Status, bool DataPlaneApplies);
}
