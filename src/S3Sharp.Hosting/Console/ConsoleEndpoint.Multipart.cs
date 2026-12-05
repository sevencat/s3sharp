using System.Globalization;
using System.Text.Json;
using S3Sharp.Hosting.Console;
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Multipart transfers driven from the browser: the console creates the upload,
/// asks for one presigned <c>PUT</c> per part, and completes the upload. The
/// record shape, part checks and commit sequence live in
/// <see cref="MultipartUploadService"/>, which the S3 data plane shares, so the
/// two protocols cannot drift apart.
/// </summary>
internal sealed partial class ConsoleEndpoint
{
    private const string ConsoleStorageClass = "STANDARD";
    private const string ConsoleEmptyMetadata = "{}";
    private const string ConsoleUploadOwner = "console";

    private async Task HandleCreateMultipartAsync(
        ConsoleScope scope,
        string bucketName,
        JsonDocument? body)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        var objects = ObjectsOf(scope);
        if (store is null || objects is null)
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

        if (await store.FindBucketAsync(bucketName, scope.CancellationToken) is null)
        {
            await WriteNoSuchBucketAsync(scope, bucketName);
            return;
        }

        var multipart = new MultipartUploadService(store, objects, _time);
        var upload = await multipart.CreateAsync(
            bucketName,
            key,
            ReadString(body, "contentType"),
            ConsoleStorageClass,
            ConsoleEmptyMetadata,
            ConsoleUploadOwner,
            checksumAlgorithm: null,
            scope.CancellationToken);

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new MultipartCreateResponse(upload.UploadId));
    }

    private async Task HandlePresignPartAsync(
        ConsoleScope scope,
        string bucketName,
        string uploadId,
        string rawPartNumber,
        JsonDocument? body)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        var objects = ObjectsOf(scope);
        if (store is null || objects is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        if (!int.TryParse(rawPartNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var partNumber)
            || partNumber is < 1 or > 10000)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "Part numbers range from 1 to 10000."));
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

        var upload = await FindScopedUploadAsync(store, bucketName, uploadId, scope.CancellationToken);
        if (upload is null)
        {
            await WriteNoSuchUploadAsync(scope, uploadId);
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

        var expiresSeconds = Math.Clamp(
            requestedSeconds ?? DefaultPresignSeconds,
            MinPresignSeconds,
            MaxPresignSeconds);

        var (scheme, host) = ResolveConsoleOrigin(scope.Context);
        var signed = SigV4RequestSigner.Sign(
            HttpMethods.Put,
            scheme,
            host,
            "/" + upload.Bucket + "/" + upload.Key,
            [
                new KeyValuePair<string, string>(
                    "partNumber",
                    partNumber.ToString(CultureInfo.InvariantCulture)),
                new KeyValuePair<string, string>("uploadId", upload.UploadId),
            ],
            PresignRegion,
            signingKey.AccessKeyId,
            signingKey.SecretAccessKey,
            TimeSpan.FromSeconds(expiresSeconds),
            timestamp: _time.GetUtcNow());

        await ConsoleJson.WriteAsync(
            scope.Context,
            StatusCodes.Status200OK,
            new PresignResponse(HttpMethods.Put, signed.Url, expiresSeconds, ContentType: null));
    }

    private async Task HandleCompleteMultipartAsync(
        ConsoleScope scope,
        string bucketName,
        string uploadId,
        JsonDocument? body)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        var objects = ObjectsOf(scope);
        if (store is null || objects is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var requested = ReadCompletedParts(body);
        if (requested is null)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(
                    ConsoleErrorCodes.BadRequest,
                    "The body must contain a parts array of {partNumber, etag} objects."));
            return;
        }

        var upload = await FindScopedUploadAsync(store, bucketName, uploadId, scope.CancellationToken);
        if (upload is null)
        {
            await WriteNoSuchUploadAsync(scope, uploadId);
            return;
        }

        var multipart = new MultipartUploadService(store, objects, _time);

        ObjectRecord committed;
        try
        {
            committed = await multipart.CompleteAsync(upload, requested, scope.CancellationToken);
        }
        catch (MultipartCompletionException failure)
        {
            await ConsoleJson.WriteErrorAsync(
                scope.Context,
                new ConsoleApiError(ConsoleErrorCodes.BadRequest, failure.Message));
            return;
        }

        await ConsoleJson.WriteAsync(scope.Context, StatusCodes.Status200OK, ToObjectSummary(committed));
    }

    private async Task HandleAbortMultipartAsync(
        ConsoleScope scope,
        string bucketName,
        string uploadId)
    {
        if (await scope.RequireRoleAsync(ConsoleRole.Operator) is null)
        {
            return;
        }

        var store = StoreOf(scope);
        var objects = ObjectsOf(scope);
        if (store is null || objects is null)
        {
            await WriteNoStoreAsync(scope);
            return;
        }

        var upload = await FindScopedUploadAsync(store, bucketName, uploadId, scope.CancellationToken);
        if (upload is null)
        {
            await WriteNoSuchUploadAsync(scope, uploadId);
            return;
        }

        await new MultipartUploadService(store, objects, _time)
            .AbortAsync(upload, scope.CancellationToken);

        scope.Context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// Resolves the upload only when it belongs to the bucket in the URL, so a
    /// console request cannot reach an upload filed under another bucket.
    /// </summary>
    private static async Task<MultipartUploadRecord?> FindScopedUploadAsync(
        IMetadataStore store,
        string bucketName,
        string uploadId,
        CancellationToken cancellationToken)
    {
        var upload = await store.FindMultipartUploadAsync(uploadId, cancellationToken);
        return upload is not null
            && string.Equals(upload.Bucket, bucketName, StringComparison.Ordinal)
                ? upload
                : null;
    }

    /// <summary>
    /// Reads <c>parts: [{partNumber, etag}]</c>. A missing array yields an empty
    /// list so the shared service reports the "needs at least one part" failure;
    /// anything structurally wrong yields <see langword="null"/>.
    /// </summary>
    private static List<CompletedPartRequest>? ReadCompletedParts(JsonDocument? body)
    {
        if (body is null || body.RootElement.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in body.RootElement.EnumerateObject())
        {
            if (!property.Name.Equals("parts", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var parts = new List<CompletedPartRequest>(property.Value.GetArrayLength());
            foreach (var element in property.Value.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                int? partNumber = null;
                string? etag = null;
                foreach (var field in element.EnumerateObject())
                {
                    if (field.Name.Equals("partNumber", StringComparison.OrdinalIgnoreCase)
                        && field.Value.ValueKind == JsonValueKind.Number
                        && field.Value.TryGetInt32(out var number))
                    {
                        partNumber = number;
                    }
                    else if (field.Name.Equals("etag", StringComparison.OrdinalIgnoreCase)
                        && field.Value.ValueKind == JsonValueKind.String)
                    {
                        etag = field.Value.GetString();
                    }
                }

                if (partNumber is null || string.IsNullOrEmpty(etag))
                {
                    return null;
                }

                parts.Add(new CompletedPartRequest(partNumber.Value, etag));
            }

            return parts;
        }

        return [];
    }

    private static Task WriteNoSuchUploadAsync(ConsoleScope scope, string uploadId) =>
        ConsoleJson.WriteErrorAsync(
            scope.Context,
            new ConsoleApiError(
                ConsoleErrorCodes.NoSuchUpload,
                $"The multipart upload '{uploadId}' does not exist."));

    private sealed record MultipartCreateResponse(string UploadId);
}
