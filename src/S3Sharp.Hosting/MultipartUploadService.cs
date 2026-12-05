using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>One part named by a completion request, with the ETag the client observed.</summary>
internal readonly record struct CompletedPartRequest(int PartNumber, string ETag);

/// <summary>Why a completion request cannot be satisfied.</summary>
internal enum MultipartCompletionFailure
{
    /// <summary>No parts were named.</summary>
    NoParts,

    /// <summary>Part numbers were not strictly ascending.</summary>
    PartOrder,

    /// <summary>A named part is missing, or its ETag does not match the stored part.</summary>
    PartMismatch,
}

/// <summary>A completion request the service refused before touching any object data.</summary>
internal sealed class MultipartCompletionException : Exception
{
    public MultipartCompletionException(MultipartCompletionFailure failure, int partNumber)
        : base(Describe(failure, partNumber))
    {
        Failure = failure;
        PartNumber = partNumber;
    }

    public MultipartCompletionFailure Failure { get; }

    /// <summary>The offending part for <see cref="MultipartCompletionFailure.PartMismatch"/>; otherwise zero.</summary>
    public int PartNumber { get; }

    private static string Describe(MultipartCompletionFailure failure, int partNumber) => failure switch
    {
        MultipartCompletionFailure.NoParts => "A completed multipart upload needs at least one part.",
        MultipartCompletionFailure.PartOrder => "The list of parts was not in ascending order.",
        _ => $"Part {partNumber} could not be found or its ETag did not match.",
    };
}

/// <summary>
/// The multipart initiate, complete and abort machinery shared by the S3 data
/// plane and the console API. It owns the record shape, part-order and ETag
/// checks, size and multipart-ETag derivation, and the commit/cleanup sequence,
/// so the two protocols cannot drift apart.
/// </summary>
internal sealed class MultipartUploadService
{
    private const string DefaultContentType = "application/octet-stream";

    private readonly IMetadataStore _store;
    private readonly XlObjectStore _objects;
    private readonly TimeProvider _time;

    public MultipartUploadService(IMetadataStore store, XlObjectStore objects, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(time);

        _store = store;
        _objects = objects;
        _time = time;
    }

    /// <summary>Returns the upload, or <see langword="null"/> when the id is unknown.</summary>
    public Task<MultipartUploadRecord?> FindAsync(
        string uploadId,
        CancellationToken cancellationToken = default) =>
        _store.FindMultipartUploadAsync(uploadId, cancellationToken);

    /// <summary>Creates the upload row and returns the id the client will use for every later call.</summary>
    public async Task<MultipartUploadRecord> CreateAsync(
        string bucket,
        string key,
        string? contentType,
        string storageClass,
        string metadataJson,
        string ownerId,
        string? checksumAlgorithm,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(bucket);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrEmpty(storageClass);
        ArgumentException.ThrowIfNullOrEmpty(metadataJson);
        ArgumentException.ThrowIfNullOrEmpty(ownerId);

        var upload = new MultipartUploadRecord(
            Guid.NewGuid().ToString("N"),
            bucket,
            key,
            _time.GetUtcNow().ToUnixTimeMilliseconds(),
            ownerId,
            contentType,
            storageClass,
            metadataJson,
            checksumAlgorithm);

        await _store.CreateMultipartUploadAsync(upload, cancellationToken);
        return upload;
    }

    /// <summary>
    /// Assembles the requested parts into the final object, replaces any current
    /// version, and removes the upload row. Throws
    /// <see cref="MultipartCompletionException"/> when the request is invalid.
    /// </summary>
    public async Task<ObjectRecord> CompleteAsync(
        MultipartUploadRecord upload,
        IReadOnlyList<CompletedPartRequest> requested,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        ArgumentNullException.ThrowIfNull(requested);

        if (requested.Count == 0)
        {
            throw new MultipartCompletionException(MultipartCompletionFailure.NoParts, 0);
        }

        for (var index = 1; index < requested.Count; index++)
        {
            if (requested[index].PartNumber <= requested[index - 1].PartNumber)
            {
                throw new MultipartCompletionException(MultipartCompletionFailure.PartOrder, 0);
            }
        }

        var stored = await _store.ListMultipartPartsAsync(upload.UploadId, cancellationToken);
        var byNumber = stored.ToDictionary(part => part.PartNumber);

        var completed = new List<MultipartPartRecord>(requested.Count);
        foreach (var part in requested)
        {
            if (!byNumber.TryGetValue(part.PartNumber, out var storedPart)
                || !string.Equals(
                    Unquote(storedPart.ETag),
                    Unquote(part.ETag),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new MultipartCompletionException(
                    MultipartCompletionFailure.PartMismatch,
                    part.PartNumber);
            }

            completed.Add(storedPart);
        }

        var objectId = XlObjectStore.MultipartObjectId(upload.UploadId);
        var manifests = new List<XlPartManifest>(completed.Count);
        foreach (var part in completed)
        {
            manifests.Add(await _objects.ReadPartManifestAsync(
                upload.Bucket,
                objectId,
                part.PartNumber,
                cancellationToken));
        }

        var replaced = await _store.FindObjectAsync(
            upload.Bucket,
            upload.Key,
            versionId: null,
            cancellationToken);
        if (replaced is not null)
        {
            await _store.DeleteObjectVersionAsync(
                upload.Bucket,
                upload.Key,
                replaced.VersionId,
                cancellationToken);
        }

        var record = new ObjectRecord(
            upload.Bucket,
            upload.Key,
            VersionId: "null",
            IsLatest: true,
            IsDeleteMarker: false,
            Size: completed.Sum(part => part.Size),
            ETag: MultipartETag.Compute(completed),
            LastModifiedMs: _time.GetUtcNow().ToUnixTimeMilliseconds(),
            ContentType: upload.ContentType ?? DefaultContentType,
            StorageClass: upload.StorageClass,
            MetadataJson: upload.MetadataJson,
            OwnerId: upload.OwnerId,
            BlobPath: null);

        var committed = await _objects.CompleteMultipartAsync(
            record,
            objectId,
            manifests,
            cancellationToken);

        // The upload row and its parts cascade away, but the part directories stay: xl.meta
        // references their payloads as the parts of the finished object.
        await _store.AbortMultipartUploadAsync(upload.UploadId, cancellationToken);

        if (replaced is not null)
        {
            await _objects.DeleteAsync(replaced, cancellationToken);
        }

        return committed;
    }

    /// <summary>Removes the upload row and its part directories.</summary>
    public async Task AbortAsync(
        MultipartUploadRecord upload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);

        await _store.AbortMultipartUploadAsync(upload.UploadId, cancellationToken);
        await _objects.AbortMultipartAsync(
            upload.Bucket,
            XlObjectStore.MultipartObjectId(upload.UploadId),
            cancellationToken);
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1]
            : value;
}
