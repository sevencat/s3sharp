using System.Text.Json;

namespace S3Sharp.Storage.Data;

/// <summary>
/// Reads and writes the metadata documents under one storage root. Every write goes to a temporary
/// file in the same directory, is flushed to the device, and is then renamed over the target, so a
/// reader either sees the previous document or the new one and never a half-written file.
/// </summary>
public sealed class XlManifestStore
{
    /// <summary>How long a read waits out the Windows swap gap, one millisecond at a time.</summary>
    private const int SwapRetryCount = 8;

    private readonly string _rootPath;

    public XlManifestStore(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _rootPath = Path.GetFullPath(rootPath);
    }

    public static byte[] Serialize(XlObjectManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        return JsonSerializer.SerializeToUtf8Bytes(manifest, XlJsonContext.Default.XlObjectManifest);
    }

    public static XlObjectManifest Deserialize(ReadOnlySpan<byte> json)
    {
        XlObjectManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(json, XlJsonContext.Default.XlObjectManifest);
        }
        catch (JsonException exception)
        {
            throw new XlManifestException("xl.meta is not valid JSON: " + exception.Message, exception);
        }

        if (manifest is null)
        {
            throw new XlManifestException("xl.meta is empty.");
        }

        Validate(manifest);
        return manifest;
    }

    public static byte[] Serialize(XlPartManifest part)
    {
        ArgumentNullException.ThrowIfNull(part);

        return JsonSerializer.SerializeToUtf8Bytes(part, XlJsonContext.Default.XlPartManifest);
    }

    public static XlPartManifest DeserializePart(ReadOnlySpan<byte> json)
    {
        XlPartManifest? part;
        try
        {
            part = JsonSerializer.Deserialize(json, XlJsonContext.Default.XlPartManifest);
        }
        catch (JsonException exception)
        {
            throw new XlManifestException("part.meta is not valid JSON: " + exception.Message, exception);
        }

        if (part is null)
        {
            throw new XlManifestException("part.meta is empty.");
        }

        ValidatePart(part);
        return part;
    }

    public XlObjectManifest ReadManifest(string bucket, string objectId)
    {
        return ReadManifestFile(Path.Combine(_rootPath, XlLayout.ManifestRelativePath(bucket, objectId)));
    }

    public static XlObjectManifest ReadManifestFile(string path)
    {
        return Deserialize(ReadAllBytesShared(path));
    }

    public void WriteManifest(XlObjectManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var path = Path.Combine(_rootPath, XlLayout.ManifestRelativePath(manifest.Bucket, manifest.ObjectId));
        WriteAtomically(path, Serialize(manifest));
    }

    /// <summary>
    /// Writes the manifest of one uploaded part next to its payload, so a later request can merge
    /// the part without re-reading the payload.
    /// </summary>
    public void WritePartManifest(string bucket, string objectId, XlPartManifest part)
    {
        ArgumentException.ThrowIfNullOrEmpty(bucket);
        ArgumentException.ThrowIfNullOrEmpty(objectId);
        ArgumentNullException.ThrowIfNull(part);

        var path = Path.Combine(
            _rootPath,
            XlLayout.PartManifestRelativePath(bucket, objectId, part.PartNumber));
        WriteAtomically(path, Serialize(part));
    }

    public XlPartManifest ReadPartManifest(string bucket, string objectId, int partNumber)
    {
        ArgumentException.ThrowIfNullOrEmpty(bucket);
        ArgumentException.ThrowIfNullOrEmpty(objectId);
        ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);

        var path = Path.Combine(
            _rootPath,
            XlLayout.PartManifestRelativePath(bucket, objectId, partNumber));
        return DeserializePart(ReadAllBytesShared(path));
    }

    public static bool HasPartManifest(string rootPath, string bucket, string objectId, int partNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);

        return File.Exists(Path.Combine(
            rootPath,
            XlLayout.PartManifestRelativePath(bucket, objectId, partNumber)));
    }

    /// <summary>
    /// Writes <c>xl.format.json</c> on a fresh directory, or checks the existing one against the
    /// identity the caller expects. A mismatch means the directory belongs to another deployment, so
    /// it is refused rather than overwritten.
    /// </summary>
    public XlDiskFormat EnsureDiskFormat(string diskId, int setIndex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diskId);
        ArgumentOutOfRangeException.ThrowIfNegative(setIndex);

        if (!File.Exists(DiskFormatPath))
        {
            var created = new XlDiskFormat(XlManifestVersion.Current, diskId, setIndex, DateTimeOffset.UtcNow);
            WriteDiskFormat(created);
            return created;
        }

        var existing = ReadDiskFormat();
        if (!string.Equals(existing.DiskId, diskId, StringComparison.Ordinal))
        {
            throw new XlManifestException(
                $"The directory at '{_rootPath}' is registered as '{existing.DiskId}', not '{diskId}'.");
        }

        if (existing.SetIndex != setIndex)
        {
            throw new XlManifestException(
                $"The directory at '{_rootPath}' is registered at set index {existing.SetIndex}, not {setIndex}.");
        }

        return existing;
    }

    public void WriteDiskFormat(XlDiskFormat format)
    {
        ArgumentNullException.ThrowIfNull(format);

        WriteAtomically(
            DiskFormatPath,
            JsonSerializer.SerializeToUtf8Bytes(format, XlJsonContext.Default.XlDiskFormat));
    }

    public XlDiskFormat ReadDiskFormat()
    {
        if (!File.Exists(DiskFormatPath))
        {
            throw new XlManifestException($"The directory at '{_rootPath}' has no {XlLayout.DiskFormatFileName}.");
        }

        XlDiskFormat? format;
        try
        {
            format = JsonSerializer.Deserialize(
                ReadAllBytesShared(DiskFormatPath),
                XlJsonContext.Default.XlDiskFormat);
        }
        catch (JsonException exception)
        {
            throw new XlManifestException(
                $"{XlLayout.DiskFormatFileName} is not valid JSON: " + exception.Message,
                exception);
        }

        if (format is null)
        {
            throw new XlManifestException($"{XlLayout.DiskFormatFileName} is empty.");
        }

        if (format.FormatVersion != XlManifestVersion.Current)
        {
            throw new XlManifestException(
                $"Unsupported {XlLayout.DiskFormatFileName} version {format.FormatVersion}; " +
                $"this build understands {XlManifestVersion.Current}.");
        }

        if (string.IsNullOrEmpty(format.DiskId))
        {
            throw new XlManifestException($"{XlLayout.DiskFormatFileName} has no disk id.");
        }

        return format;
    }

    /// <summary>
    /// Writes <paramref name="content"/> to a fresh temporary file next to <paramref name="path"/>
    /// and swaps it into place. On Windows the swap uses <see cref="File.Replace(string, string, string?)"/>
    /// because a rename over a file another handle has open is refused even when that handle shares
    /// delete; on Unix a plain rename is already atomic. The temporary name is unique so two writers
    /// racing on the same target do not collide on it.
    /// </summary>
    public static void WriteAtomically(string path, ReadOnlySpan<byte> content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var directory = Path.GetDirectoryName(Path.GetFullPath(path))
            ?? throw new ArgumentException($"'{path}' does not name a file inside a directory.", nameof(path));
        Directory.CreateDirectory(directory);

        var temporary = Path.Combine(
            directory,
            Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");

        try
        {
            using (var stream = new FileStream(
                temporary,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16 * 1024))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            if (OperatingSystem.IsWindows() && File.Exists(path))
            {
                File.Replace(temporary, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporary, path, overwrite: true);
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        FlushDirectory(directory);
    }

    /// <summary>
    /// Opens with <see cref="FileShare.Delete"/> so the swap can proceed while the read is in
    /// flight; the open handle keeps reading the bytes the directory entry pointed at, which is
    /// exactly the old-or-new guarantee the writers provide. Windows swaps the directory entry
    /// through <c>ReplaceFile</c>, which removes the old name a moment before the new one appears,
    /// so a miss is retried briefly instead of being reported.
    /// </summary>
    internal static byte[] ReadAllBytesShared(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                var buffer = new byte[stream.Length];
                stream.ReadExactly(buffer);
                return buffer;
            }
            catch (Exception exception) when (
                attempt < SwapRetryCount
                && exception is IOException or UnauthorizedAccessException)
            {
                // The Windows swap removes the old name and takes it exclusively for an instant;
                // both clear within a millisecond, while a real I/O or permission failure persists
                // past the retries and is rethrown.
                Thread.Sleep(1);
            }
        }
    }

    private static void FlushDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows has no directory handle to flush; the move is ordered by the file system.
            return;
        }

        try
        {
            using var handle = File.OpenHandle(
                directory,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.FlushToDisk(handle);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Not every platform or file system allows flushing a directory. The rename already
            // guarantees that a reader sees a complete document, so this only costs durability of
            // the rename itself across a power cut.
        }
    }

    private string DiskFormatPath => Path.Combine(_rootPath, XlLayout.DiskFormatFileName);

    private static void Validate(XlObjectManifest manifest)
    {
        if (manifest.FormatVersion > XlManifestVersion.Current)
        {
            throw new XlManifestException(
                $"Unsupported xl.meta format version {manifest.FormatVersion}; " +
                $"this build understands up to {XlManifestVersion.Current}.");
        }

        if (manifest.FormatVersion < 1)
        {
            throw new XlManifestException($"Invalid xl.meta format version {manifest.FormatVersion}.");
        }

        RequireText(manifest.Bucket, "Bucket");
        RequireText(manifest.Key, "Key");
        RequireText(manifest.ObjectId, "ObjectId");

        if (manifest.ContentLength < 0)
        {
            throw new XlManifestException($"xl.meta has a negative content length ({manifest.ContentLength}).");
        }

        if (manifest.Parts is null)
        {
            throw new XlManifestException("xl.meta has no parts array.");
        }

        if (manifest.Metadata is null || manifest.Tags is null)
        {
            throw new XlManifestException("xl.meta has no metadata or tags object.");
        }

        foreach (var part in manifest.Parts)
        {
            if (part is null)
            {
                throw new XlManifestException("xl.meta contains an empty part entry.");
            }

            if (part.PartNumber < 1)
            {
                throw new XlManifestException($"xl.meta has an invalid part number ({part.PartNumber}).");
            }

            RequireText(part.PayloadPath, "Part.PayloadPath");
        }
    }

    private static void RequireText(string? value, string name)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new XlManifestException($"The manifest is missing the required field '{name}'.");
        }
    }

    private static void ValidatePart(XlPartManifest part)
    {
        if (part.PartNumber < 1)
        {
            throw new XlManifestException($"part.meta has an invalid part number ({part.PartNumber}).");
        }

        if (part.Size < 0)
        {
            throw new XlManifestException($"part.meta has a negative size ({part.Size}).");
        }

        RequireText(part.PayloadPath, "Part.PayloadPath");
    }
}
