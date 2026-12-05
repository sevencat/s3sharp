using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Storage.Data;

/// <summary>
/// The data plane in front of the <c>objects/</c> tree: it writes one object's payload and its
/// <c>xl.meta</c>, then commits the metadata row.
/// </summary>
/// <remarks>
/// <para>
/// Every object lives under one root directory as <c>objects/&lt;bucketHash&gt;/&lt;objectId&gt;</c>:
/// the payload is one <c>data</c> file laid out exactly as uploaded, and <c>xl.meta</c> records its
/// size and checksum. The metadata row is written last so a failed commit never leaves a visible
/// object behind.
/// </para>
/// <para>
/// A single-part object is streamed straight from its file. A multipart object has one payload file
/// per part and is assembled in memory, which is enough for the object sizes this build accepts.
/// </para>
/// </remarks>
public sealed class XlObjectStore
{
    private const int CopyBufferSize = 1024 * 1024;
    private const string DefaultContentType = "application/octet-stream";
    private const string FirstPartName = "part.01";
    private const string RootDiskId = "data";

    private static readonly IReadOnlyDictionary<string, string> EmptyMap =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private readonly string _rootPath;
    private readonly XlManifestStore _manifests;
    private readonly IMetadataStore _metadata;

    /// <summary>Creates a store that keeps every payload under one root directory.</summary>
    /// <param name="rootPath">Directory that holds <c>xl.format.json</c> and the <c>objects/</c> tree.</param>
    /// <param name="metadata">Committed object rows.</param>
    public XlObjectStore(string rootPath, IMetadataStore metadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        _metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        _rootPath = Path.GetFullPath(rootPath);
        _manifests = new XlManifestStore(_rootPath);

        Directory.CreateDirectory(_rootPath);
        _manifests.EnsureDiskFormat(RootDiskId, setIndex: 0);
    }

    /// <summary>
    /// Streams <paramref name="content"/> into a fresh payload file, writes <c>xl.meta</c> next to
    /// it, and only then commits <paramref name="record"/> to the metadata store.
    /// </summary>
    /// <remarks>
    /// When <see cref="ObjectRecord.BlobPath"/> is <see langword="null"/> a new object id is
    /// generated, so a new version never overwrites the blobs of an older one. An object id names
    /// one immutable payload: re-putting the same id is rejected rather than overwriting live data.
    /// </remarks>
    /// <returns>The record as committed, with <see cref="ObjectRecord.BlobPath"/> and the measured size.</returns>
    public async Task<ObjectRecord> PutAsync(
        ObjectRecord record,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(content);

        var objectId = string.IsNullOrEmpty(record.BlobPath)
            ? Guid.NewGuid().ToString("N")
            : ObjectIdOf(record.BlobPath);

        var relativePath = XlLayout.PayloadRelativePath(record.Bucket, objectId);
        var payloadPath = Path.Combine(_rootPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(payloadPath)!);

        long length;
        string checksum;
        try
        {
            (length, checksum) = await WritePayloadAsync(payloadPath, content, cancellationToken);
        }
        catch
        {
            TryDeleteObjectDirectory(record.Bucket, objectId);
            throw;
        }

        var part = new XlPartManifest(
            1,
            FirstPartName,
            length,
            record.ETag,
            checksum,
            relativePath);
        var manifest = BuildManifest(record, objectId, length, new[] { part });
        return await WriteManifestAndCommitAsync(record, objectId, length, manifest, cancellationToken);
    }

    /// <summary>
    /// Opens the payload for reading. A single-part object is opened in place; a multipart object is
    /// read back into memory.
    /// </summary>
    /// <exception cref="XlObjectNotFoundException">The manifest or a payload file is missing.</exception>
    /// <exception cref="XlManifestException">A payload file does not match its recorded size or checksum.</exception>
    public Task<Stream> GetAsync(ObjectRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        var manifest = ReadManifest(record);
        return Task.FromResult(OpenPayload(record, manifest));
    }

    /// <summary>
    /// Removes the object directory. Deleting an object that is already gone is a success, matching
    /// S3 delete semantics.
    /// </summary>
    public Task DeleteAsync(ObjectRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrEmpty(record.BlobPath))
        {
            TryDeleteObjectDirectory(record.Bucket, ObjectIdOf(record.BlobPath));
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes one multipart part into its own <c>part.NN</c> directory without touching metadata:
    /// an uploaded part is not a visible object until the upload is completed.
    /// </summary>
    /// <returns>The part's manifest, to be passed back to <see cref="CompleteMultipartAsync"/>.</returns>
    public async Task<XlPartManifest> WritePartAsync(
        string bucket,
        string objectId,
        int partNumber,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(bucket);
        ArgumentException.ThrowIfNullOrEmpty(objectId);
        ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);
        ArgumentNullException.ThrowIfNull(content);

        var partDirectory = XlLayout.PartRelativePath(bucket, objectId, partNumber);

        // Re-uploading a part replaces it, and the payload writer refuses to overwrite an existing
        // file, so the previous attempt is dropped before the new one starts.
        TryDeleteDirectory(partDirectory);

        var relativePath = XlLayout.PartPayloadRelativePath(bucket, objectId, partNumber);
        var payloadPath = Path.Combine(_rootPath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(payloadPath)!);

        long length;
        string checksum;
        try
        {
            (length, checksum) = await WritePayloadAsync(payloadPath, content, cancellationToken);
        }
        catch
        {
            TryDeleteDirectory(partDirectory);
            throw;
        }

        var part = new XlPartManifest(
            partNumber,
            XlLayout.PartDirectoryName(partNumber),
            length,
            Quote(checksum),
            checksum,
            relativePath);

        try
        {
            _manifests.WritePartManifest(bucket, objectId, part);
        }
        catch
        {
            TryDeleteDirectory(partDirectory);
            throw;
        }

        return part;
    }

    /// <summary>
    /// Reads the manifest of one uploaded part. The identity is derived from the upload id, so
    /// completing an upload needs nothing but the id.
    /// </summary>
    /// <exception cref="XlManifestException">The part manifest is missing.</exception>
    public Task<XlPartManifest> ReadPartManifestAsync(
        string bucket,
        string objectId,
        int partNumber,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(bucket);
        ArgumentException.ThrowIfNullOrEmpty(objectId);
        ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return Task.FromResult(_manifests.ReadPartManifest(bucket, objectId, partNumber));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new XlManifestException(
                $"The manifest of part {partNumber} for object '{objectId}' is missing.", exception);
        }
    }

    /// <summary>
    /// Removes the part directories of an abandoned upload. Part manifests live inside them, so
    /// nothing else refers to the tree once the metadata rows are gone.
    /// </summary>
    public Task AbortMultipartAsync(
        string bucket,
        string objectId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(bucket);
        ArgumentException.ThrowIfNullOrEmpty(objectId);
        cancellationToken.ThrowIfCancellationRequested();

        // Aborting may race a part upload, so a directory that is recreated afterwards is left for
        // the next abort instead of being an error.
        TryDeleteDirectory(XlLayout.ObjectRelativePath(bucket, objectId));
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stable object id of the parts of one upload. Deriving it from the upload id keeps every
    /// request independent: upload, list, complete and abort all find the same directory without
    /// storing an extra column in the metadata database.
    /// </summary>
    public static string MultipartObjectId(string uploadId)
    {
        ArgumentException.ThrowIfNullOrEmpty(uploadId);

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(uploadId));
        return "mp" + Convert.ToHexString(digest, 0, 16).ToLowerInvariant();
    }

    /// <summary>
    /// Merges already written parts into one object: the parts' manifests are recorded in
    /// <c>PartNumber</c> order, <c>ContentLength</c> becomes their sum, and the metadata row is
    /// committed. Nothing is re-copied and no part directory is touched.
    /// </summary>
    /// <remarks>
    /// If the manifest or the metadata commit fails, only the <c>xl.meta</c> document is removed;
    /// the part directories stay so the caller can retry the completion.
    /// </remarks>
    public async Task<ObjectRecord> CompleteMultipartAsync(
        ObjectRecord record,
        string objectId,
        IReadOnlyList<XlPartManifest> parts,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrEmpty(objectId);
        ArgumentNullException.ThrowIfNull(parts);

        if (parts.Count == 0)
        {
            throw new ArgumentException("A multipart object needs at least one part.", nameof(parts));
        }

        var ordered = parts.OrderBy(part => part.PartNumber).ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            if (ordered[index].PartNumber < 1)
            {
                throw new ArgumentException(
                    $"Part number {ordered[index].PartNumber} is invalid.",
                    nameof(parts));
            }

            if (index > 0 && ordered[index].PartNumber == ordered[index - 1].PartNumber)
            {
                throw new ArgumentException(
                    $"Part number {ordered[index].PartNumber} appears more than once.",
                    nameof(parts));
            }
        }

        long length = 0;
        foreach (var part in ordered)
        {
            length = checked(length + part.Size);
        }

        var manifest = BuildManifest(record, objectId, length, ordered);

        var committed = record with
        {
            BlobPath = XlLayout.ObjectRelativePath(record.Bucket, objectId),
            Size = length,
        };

        try
        {
            _manifests.WriteManifest(manifest);
            await _metadata.PutObjectAsync(committed, cancellationToken);
        }
        catch
        {
            TryDeleteManifest(record.Bucket, objectId);
            throw;
        }

        return committed;
    }

    /// <summary>
    /// Writes the manifest, commits the metadata row, and removes the half-written directory if
    /// either step fails.
    /// </summary>
    private async Task<ObjectRecord> WriteManifestAndCommitAsync(
        ObjectRecord record,
        string objectId,
        long length,
        XlObjectManifest manifest,
        CancellationToken cancellationToken)
    {
        try
        {
            _manifests.WriteManifest(manifest);
        }
        catch
        {
            TryDeleteObjectDirectory(record.Bucket, objectId);
            throw;
        }

        var committed = record with
        {
            BlobPath = XlLayout.ObjectRelativePath(record.Bucket, objectId),
            Size = length,
        };

        try
        {
            await _metadata.PutObjectAsync(committed, cancellationToken);
        }
        catch
        {
            TryDeleteObjectDirectory(record.Bucket, objectId);
            throw;
        }

        return committed;
    }

    private Stream OpenPayload(ObjectRecord record, XlObjectManifest manifest)
    {
        if (manifest.Parts.Count == 1)
        {
            var single = manifest.Parts[0];
            var path = Path.Combine(_rootPath, single.PayloadPath);

            try
            {
                return new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 64 * 1024,
                    useAsync: true);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new XlObjectNotFoundException(
                    $"The payload '{single.PayloadPath}' of object '{record.Key}' is missing.", exception);
            }
        }

        // A multipart object has one payload file per part; joining them needs the bytes of every
        // part anyway, so the result is assembled in memory.
        using var payload = new MemoryStream();
        foreach (var part in manifest.Parts)
        {
            payload.Write(ReadVerifiedPayload(record, part));
        }

        return new MemoryStream(payload.ToArray(), writable: false);
    }

    private byte[] ReadVerifiedPayload(ObjectRecord record, XlPartManifest part)
    {
        byte[] bytes;
        try
        {
            bytes = XlManifestStore.ReadAllBytesShared(Path.Combine(_rootPath, part.PayloadPath));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new XlObjectNotFoundException(
                $"The payload '{part.PayloadPath}' of object '{record.Key}' is missing.", exception);
        }

        if (bytes.Length != part.Size)
        {
            throw new XlManifestException(
                $"The payload '{part.PayloadPath}' of object '{record.Key}' is {bytes.Length} bytes, " +
                $"but xl.meta records {part.Size}.");
        }

        if (!string.Equals(Checksum(bytes), part.ChecksumSha256, StringComparison.Ordinal))
        {
            throw new XlManifestException(
                $"The payload '{part.PayloadPath}' of object '{record.Key}' does not match its checksum.");
        }

        return bytes;
    }

    private XlObjectManifest ReadManifest(ObjectRecord record)
    {
        if (string.IsNullOrEmpty(record.BlobPath))
        {
            throw new ArgumentException(
                $"Object '{record.Key}' has no blob path to read from.",
                nameof(record));
        }

        try
        {
            return _manifests.ReadManifest(record.Bucket, ObjectIdOf(record.BlobPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new XlObjectNotFoundException(record.Bucket, record.Key, record.VersionId);
        }
    }

    private static XlObjectManifest BuildManifest(
        ObjectRecord record,
        string objectId,
        long length,
        IReadOnlyList<XlPartManifest> parts)
    {
        return new XlObjectManifest(
            XlManifestVersion.Current,
            record.Bucket,
            record.Key,
            record.VersionId,
            objectId,
            record.ETag,
            length,
            string.IsNullOrEmpty(record.ContentType) ? DefaultContentType : record.ContentType,
            record.LastModifiedMs,
            record.IsDeleteMarker,
            parts,
            ParseMetadata(record.MetadataJson),
            EmptyMap,
            CacheControl: null,
            ContentDisposition: null);
    }

    private static IReadOnlyDictionary<string, string> ParseMetadata(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return EmptyMap;
        }

        return JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson)
            ?? EmptyMap;
    }

    private static async Task<(long Length, string Checksum)> WritePayloadAsync(
        string path,
        Stream content,
        CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        try
        {
            await using var file = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                useAsync: true);

            long length = 0;
            while (true)
            {
                var read = await content.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                length += read;
            }

            file.Flush(flushToDisk: true);
            return (length, Hex(hash.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string Checksum(ReadOnlySpan<byte> bytes) => Hex(SHA256.HashData(bytes));

    private static string Hex(ReadOnlySpan<byte> digest) =>
        Convert.ToHexString(digest).ToLowerInvariant();

    internal static string ObjectIdOf(string blobPath)
    {
        var trimmed = blobPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var objectId = Path.GetFileName(trimmed);

        if (string.IsNullOrEmpty(objectId))
        {
            throw new ArgumentException(
                $"'{blobPath}' does not name an object directory.",
                nameof(blobPath));
        }

        return objectId;
    }

    private void TryDeleteManifest(string bucket, string objectId)
    {
        try
        {
            File.Delete(Path.Combine(_rootPath, XlLayout.ManifestRelativePath(bucket, objectId)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A manifest without a metadata row is invisible.
        }
    }

    private void TryDeleteDirectory(string relativeDirectory)
    {
        try
        {
            var directory = Path.Combine(_rootPath, relativeDirectory);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover directory without a metadata row is invisible to readers.
        }
    }

    private void TryDeleteObjectDirectory(string bucket, string objectId)
    {
        TryDeleteDirectory(XlLayout.ObjectRelativePath(bucket, objectId));
    }

    private static string Quote(string checksum) => "\"" + checksum + "\"";
}
