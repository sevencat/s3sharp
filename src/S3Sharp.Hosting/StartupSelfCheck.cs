using Microsoft.Extensions.Hosting;

namespace S3Sharp.Hosting;

/// <summary>
/// The startup self-check of the storage root: it refuses a network path, proves the data and
/// metadata directories are writable, and holds an exclusive lock beside the metadata database
/// so a second process cannot open the same volume.
/// </summary>
/// <remarks>
/// <para>
/// The lock file stays open for as long as the host runs, so <see cref="StopAsync"/> (or
/// <see cref="Dispose"/>) is what hands the volume back. The file itself is only the rendezvous
/// point: an empty <c>metadata.db.lock</c> left behind by a crash holds nothing and is reopened
/// normally, while a live process keeps the share mode closed.
/// </para>
/// <para>
/// A share is refused rather than warned about because the metadata database runs in WAL mode,
/// and the file locking that keeps its readers and writer apart is not reliable over SMB or NFS.
/// Two processes on one volume would also each believe they own the object tree, which is exactly
/// what the single-instance lock exists to prevent.
/// </para>
/// </remarks>
internal sealed class StartupSelfCheck : IHostedService, IDisposable
{
    /// <summary>Lock file placed next to the metadata database.</summary>
    internal const string LockFileName = "metadata.db.lock";

    /// <summary>Probe file written and removed again to prove the data directory is writable.</summary>
    internal const string WriteProbeFileName = ".s3sharp-write-probe";

    private readonly FileStream _lock;
    private int _disposed;

    private StartupSelfCheck(FileStream lockStream, string lockPath)
    {
        _lock = lockStream;
        LockPath = lockPath;
    }

    /// <summary>Absolute path of the lock file this check holds open.</summary>
    internal string LockPath { get; }

    /// <summary>Runs the checks and takes the lock, or throws with an actionable message.</summary>
    /// <param name="dataDirectory">Root that holds <c>objects/</c> and <c>xl.format.json</c>.</param>
    /// <param name="metadataPath">Absolute path of the metadata database file.</param>
    /// <param name="allowNetworkDataDirectory">
    /// Skips only the network-path rejection; the writability and single-instance checks still run.
    /// </param>
    internal static StartupSelfCheck Run(
        string dataDirectory,
        string metadataPath,
        bool allowNetworkDataDirectory)
    {
        var root = Path.GetFullPath(dataDirectory);
        var database = Path.GetFullPath(metadataPath);
        var databaseDirectory = Path.GetDirectoryName(database) ?? root;

        if (!allowNetworkDataDirectory)
        {
            RejectNetworkPath(root, nameof(S3SharpStorageOptions.DataDirectory));
            if (!string.Equals(databaseDirectory, root, StringComparison.OrdinalIgnoreCase))
            {
                RejectNetworkPath(databaseDirectory, nameof(S3SharpStorageOptions.MetadataPath));
            }
        }

        EnsureDirectory(root);
        EnsureDirectory(databaseDirectory);
        VerifyWritable(root);

        var lockPath = Path.Combine(databaseDirectory, LockFileName);
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"Another S3Sharp process already owns the metadata database in '{databaseDirectory}': "
                + $"the lock file '{lockPath}' is held open exclusively. Stop the other process and "
                + "start this one again.",
                ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException(
                $"The metadata directory '{databaseDirectory}' is not writable, so the single-instance "
                + $"lock '{lockPath}' cannot be created: {ex.Message}",
                ex);
        }

        return new StartupSelfCheck(lockStream, lockPath);
    }

    /// <summary>
    /// Describes why <paramref name="directory"/> looks like a network path, or
    /// <see langword="null"/> when it is a local one.
    /// </summary>
    internal static string? DescribeNetworkPath(string directory)
    {
        if (directory.StartsWith(@"\\", StringComparison.Ordinal)
            || directory.StartsWith("//", StringComparison.Ordinal))
        {
            return "is a UNC path";
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var root = Path.GetPathRoot(directory);
        if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
        {
            return null;
        }

        try
        {
            if (new DriveInfo(root).DriveType == DriveType.Network)
            {
                return $"is on the mapped network drive {root.TrimEnd(Path.DirectorySeparatorChar)}";
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            // A drive letter that cannot be inspected is not a network path; the write check
            // reports the real reason a moment later.
        }

        return null;
    }

    private static void RejectNetworkPath(string directory, string optionName)
    {
        var reason = DescribeNetworkPath(directory);
        if (reason is null)
        {
            return;
        }

        throw new InvalidOperationException(
            $"'{directory}' {reason}. S3Sharp keeps its SQLite metadata and its object files on one "
            + "volume, and the file locking that keeps them consistent is not reliable on a network "
            + $"share. Point {optionName} at a local disk, or set "
            + $"{nameof(S3SharpStorageOptions.AllowNetworkDataDirectory)} to true to start anyway.");
    }

    private static void EnsureDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The storage directory '{directory}' cannot be created: {ex.Message} Check that the "
                + "configured data and metadata paths name directories the process can create.",
                ex);
        }
    }

    private static void VerifyWritable(string directory)
    {
        var probePath = Path.Combine(directory, WriteProbeFileName);
        try
        {
            using var probe = new FileStream(
                probePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The data directory '{directory}' is not writable: {ex.Message} Point "
                + $"{nameof(S3SharpStorageOptions.DataDirectory)} at a directory the process can "
                + "create and write to.",
                ex);
        }
    }

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedService.StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Releases the single-instance lock.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _lock.Dispose();
        }
    }
}
