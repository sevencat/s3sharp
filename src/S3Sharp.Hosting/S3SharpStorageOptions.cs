namespace S3Sharp.Hosting;

/// <summary>
/// Where the standalone host keeps its metadata and objects.
/// </summary>
public sealed class S3SharpStorageOptions
{
    /// <summary>
    /// Root directory for the metadata database and the object store. Resolved
    /// against the process working directory when relative.
    /// </summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>
    /// Metadata database file. <see langword="null"/> keeps it inside
    /// <see cref="DataDirectory"/> as <c>metadata.db</c>.
    /// </summary>
    public string? MetadataPath { get; set; }

    /// <summary>
    /// Absolute path of the metadata database. Without an explicit
    /// <see cref="MetadataPath"/> it is <c>metadata.db</c> in the storage root,
    /// which keeps the database and the objects together in one directory.
    /// </summary>
    public string MetadataFilePath =>
        string.IsNullOrWhiteSpace(MetadataPath)
            ? Path.Combine(Path.GetFullPath(DataDirectory), "metadata.db")
            : Path.GetFullPath(MetadataPath);

    /// <summary>Group-commit window of the metadata writer.</summary>
    public TimeSpan MetaWriterCoalescingWindow { get; set; } = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// Verifies the storage root before the host starts: a network path is refused, the data
    /// directory must be writable, and the metadata volume is locked to this process. On by
    /// default; turning it off is the escape hatch for an embedder that has already run its own
    /// checks.
    /// </summary>
    public bool EnableStartupSelfCheck { get; set; } = true;

    /// <summary>
    /// Keeps the self-check from refusing a UNC or mapped network path. Off by default because
    /// the metadata database's file locking is not reliable on a share; turn it on only when the
    /// share is known to provide correct byte-range and locking semantics.
    /// </summary>
    public bool AllowNetworkDataDirectory { get; set; }

    /// <summary>
    /// Root access key seeded on startup. Both halves are required together;
    /// an existing key with the same id is left untouched.
    /// </summary>
    public string? BootstrapAccessKeyId { get; set; }

    /// <summary>The secret paired with <see cref="BootstrapAccessKeyId"/>.</summary>
    public string? BootstrapSecretAccessKey { get; set; }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(DataDirectory))
        {
            throw new InvalidOperationException($"{nameof(DataDirectory)} must be a directory path.");
        }

        if (MetaWriterCoalescingWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MetaWriterCoalescingWindow),
                MetaWriterCoalescingWindow,
                "The coalescing window cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(BootstrapAccessKeyId)
            != string.IsNullOrWhiteSpace(BootstrapSecretAccessKey))
        {
            throw new InvalidOperationException(
                $"{nameof(BootstrapAccessKeyId)} and {nameof(BootstrapSecretAccessKey)} must be set together.");
        }
    }
}
