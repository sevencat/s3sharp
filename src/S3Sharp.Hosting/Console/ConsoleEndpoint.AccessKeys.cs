using System.Globalization;
using System.Text.Json;
using S3Sharp.Hosting.Console;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Access-key lifecycle. Every route needs <see cref="ConsoleRole.Admin"/>;
/// the secret leaves the server exactly once, in the create and rotate
/// responses. Listings never carry it.
/// </summary>
internal sealed partial class ConsoleEndpoint
{
    private async Task HandleListAccessKeysAsync(ConsoleScope scope)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Admin) is null)
        {
            return;
        }

        if (!HasMetadata(scope))
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var keys = await scope.Credentials.ListAccessKeysAsync(scope.CancellationToken);
        var response = new List<AccessKeyResponse>(keys.Count);
        foreach (var key in keys)
        {
            response.Add(ToAccessKeyResponse(key));
        }

        await ConsoleJson.WriteAsync(scope.Context, StatusCodes.Status200OK, response);
    }

    private async Task HandleCreateAccessKeyAsync(ConsoleScope scope, JsonDocument? body)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Admin) is null)
        {
            return;
        }

        if (!HasMetadata(scope))
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        if (!TryReadOptionalTimestamp(body, "expiresAt", out var expiresAtMs))
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "expiresAt must be an ISO 8601 timestamp or null."));
            return;
        }

        var created = await scope.Credentials.CreateAccessKeyAsync(
            ReadString(body, "description"),
            expiresAtMs,
            scope.CancellationToken);

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status201Created,
            ToAccessKeySecretResponse(created));
    }

    private async Task HandleDeleteAccessKeyAsync(ConsoleScope scope, string accessKeyId)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Admin) is null)
        {
            return;
        }

        if (!HasMetadata(scope))
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var key = await scope.Credentials.FindAccessKeyAsync(accessKeyId, scope.CancellationToken);
        if (key is null)
        {
            await WriteNoSuchAccessKeyAsync(scope, accessKeyId);
            return;
        }

        if (key.IsRoot)
        {
            await WriteRootKeyImmutableAsync(scope, key.AccessKeyId);
            return;
        }

        await scope.Credentials.DeleteAccessKeyAsync(key.AccessKeyId, scope.CancellationToken);
        scope.Context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private async Task HandleRotateAccessKeyAsync(ConsoleScope scope, string accessKeyId)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Admin) is null)
        {
            return;
        }

        if (!HasMetadata(scope))
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var key = await scope.Credentials.FindAccessKeyAsync(accessKeyId, scope.CancellationToken);
        if (key is null)
        {
            await WriteNoSuchAccessKeyAsync(scope, accessKeyId);
            return;
        }

        if (key.IsRoot)
        {
            await WriteRootKeyImmutableAsync(scope, key.AccessKeyId);
            return;
        }

        // The key can disappear between the lookup and the write; the store
        // reports that as null and the caller still gets a plain 404.
        var rotated = await scope.Credentials.RotateAccessKeyAsync(key.AccessKeyId, scope.CancellationToken);
        if (rotated is null)
        {
            await WriteNoSuchAccessKeyAsync(scope, accessKeyId);
            return;
        }

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            ToAccessKeySecretResponse(rotated));
    }

    private static bool HasMetadata(ConsoleScope scope) =>
        scope.Context.RequestServices.GetService<IMetadataStore>() is not null;

    /// <summary>
    /// Reads an optional timestamp property as Unix milliseconds. A missing or
    /// null property is valid and yields <see langword="null"/>; anything that
    /// is not an ISO 8601 string fails.
    /// </summary>
    private static bool TryReadOptionalTimestamp(JsonDocument? body, string name, out long? valueMs)
    {
        valueMs = null;
        if (body is null || body.RootElement.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        foreach (var property in body.RootElement.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (property.Value.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(
                    property.Value.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var parsed))
            {
                return false;
            }

            valueMs = parsed.ToUnixTimeMilliseconds();
            return true;
        }

        return true;
    }

    private static AccessKeyResponse ToAccessKeyResponse(AccessKeyRecord key) =>
        new(
            key.AccessKeyId,
            key.Description,
            key.Status,
            key.IsRoot,
            DateTimeOffset.FromUnixTimeMilliseconds(key.CreatedAtMs),
            ToTimestamp(key.ExpiresAtMs));

    private static AccessKeySecretResponse ToAccessKeySecretResponse(AccessKeyRecord key) =>
        new(
            key.AccessKeyId,
            key.Description,
            key.Status,
            key.IsRoot,
            DateTimeOffset.FromUnixTimeMilliseconds(key.CreatedAtMs),
            ToTimestamp(key.ExpiresAtMs),
            key.SecretAccessKey);

    private static DateTimeOffset? ToTimestamp(long? valueMs) =>
        valueMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    private static Task WriteNoSuchAccessKeyAsync(ConsoleScope scope, string accessKeyId) =>
        ConsoleJson.WriteErrorAsync(
            scope.Context,
            new ConsoleApiError(
                ConsoleErrorCodes.NoSuchAccessKey,
                $"The access key '{accessKeyId}' does not exist."));

    private static Task WriteRootKeyImmutableAsync(ConsoleScope scope, string accessKeyId) =>
        ConsoleJson.WriteErrorAsync(
            scope.Context,
            new ConsoleApiError(
                ConsoleErrorCodes.RootKeyImmutable,
                $"The root access key '{accessKeyId}' cannot be changed through the console."));

    /// <summary>A key as the console shows it; the secret is deliberately absent.</summary>
    private sealed record AccessKeyResponse(
        string AccessKeyId,
        string? Description,
        AccessKeyStatus Status,
        bool IsRoot,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ExpiresAt);

    /// <summary>Create and rotate answer once with the secret the client must keep.</summary>
    private sealed record AccessKeySecretResponse(
        string AccessKeyId,
        string? Description,
        AccessKeyStatus Status,
        bool IsRoot,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ExpiresAt,
        string SecretAccessKey);
}
