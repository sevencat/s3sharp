using System.Text.Json;
using S3Sharp.Hosting.Console;
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Single-object presigned transfers. The console signs with the host's first
/// enabled root key and only signs the <c>host</c> header, so the client never
/// holds a secret and may send its own <c>Content-Type</c>.
/// </summary>
internal sealed partial class ConsoleEndpoint
{
    private const string PresignRegion = "us-east-1";
    private const int MinPresignSeconds = 60;
    private const int MaxPresignSeconds = SigV4PresignedRequest.MaxExpiresInSeconds;
    private const int DefaultPresignSeconds = 3600;

    private async Task HandlePresignAsync(
        ConsoleScope scope,
        string bucketName,
        JsonDocument? body,
        bool upload)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        if (!HasMetadata(scope))
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var key = ReadString(body, "key");
        if (string.IsNullOrEmpty(key))
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "The body must contain a non-empty key string."));
            return;
        }

        if (!TryReadOptionalInt(body, "expiresSeconds", out var requestedSeconds))
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "expiresSeconds must be an integer."));
            return;
        }

        // A configured origin wins so a reverse proxy presents the public host
        // to the browser; otherwise the request's own scheme and host are used.
        var (scheme, host) = ResolveConsoleOrigin(scope.Context);
        var contentType = ReadString(body, "contentType");
        var expiresSeconds = Math.Clamp(
            requestedSeconds ?? DefaultPresignSeconds,
            MinPresignSeconds,
            MaxPresignSeconds);

        var store = StoreOf(scope)!;
        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        if (!upload
            && await store.FindObjectAsync(bucketName, key, versionId: null, scope.CancellationToken) is null)
        {
            await WriteNoSuchKeyAsync(scope, key);
            return;
        }

        var signingKey = await FindSigningKeyAsync(scope);
        if (signingKey is null)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.NoSigningKey,
                    "No enabled root access key is available to sign presigned URLs."));
            return;
        }

        var method = upload ? HttpMethods.Put : HttpMethods.Get;
        var signed = SigV4RequestSigner.Sign(
            method,
            scheme,
            host,
            "/" + bucketName + "/" + key,
            query: null,
            PresignRegion,
            signingKey.AccessKeyId,
            signingKey.SecretAccessKey,
            TimeSpan.FromSeconds(expiresSeconds),
            timestamp: _time.GetUtcNow());

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new PresignResponse(
                method,
                signed.Url,
                expiresSeconds,
                upload ? contentType : null));
    }

    /// <summary>The first enabled root key, or <see langword="null"/> when the host has none.</summary>
    private async Task<AccessKeyRecord?> FindSigningKeyAsync(ConsoleScope scope)
    {
        var keys = await scope.Credentials.ListAccessKeysAsync(scope.CancellationToken);
        foreach (var key in keys)
        {
            if (key.IsRoot && key.Status == AccessKeyStatus.Enabled)
            {
                return key;
            }
        }

        return null;
    }

    private (string Scheme, string Host) ResolveConsoleOrigin(HttpContext context)
    {
        var configured = _options.ConsolePublicOrigin;
        if (!string.IsNullOrWhiteSpace(configured)
            && Uri.TryCreate(configured, UriKind.Absolute, out var origin)
            && (origin.Scheme == Uri.UriSchemeHttp || origin.Scheme == Uri.UriSchemeHttps))
        {
            return (origin.Scheme, origin.Authority);
        }

        return (context.Request.Scheme, context.Request.Host.Value ?? "localhost");
    }

    private static bool TryReadOptionalInt(JsonDocument? body, string name, out int? value)
    {
        value = null;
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

            if (property.Value.ValueKind != JsonValueKind.Number
                || !property.Value.TryGetInt32(out var parsed))
            {
                return false;
            }

            value = parsed;
            return true;
        }

        return true;
    }

    private sealed record PresignResponse(
        string Method,
        string Url,
        int ExpiresSeconds,
        string? ContentType);
}
