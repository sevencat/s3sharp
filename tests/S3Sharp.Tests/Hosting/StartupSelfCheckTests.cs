using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using S3Sharp.Hosting;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// M7h: the storage stack checks its root before it serves anything. A network path, a metadata
/// volume another process already owns, and a directory that cannot be created are refused with
/// an actionable message, while a healthy directory starts exactly as before and hands the lock
/// back on shutdown.
/// </summary>
public sealed class StartupSelfCheckTests
{
    [Fact]
    public async Task HealthyDirectoryStartsAndHandsTheLockBackOnShutdown()
    {
        var directory = NewDirectory();
        try
        {
            using var provider = Start(directory);
            var check = Assert.IsType<StartupSelfCheck>(Assert.Single(provider.GetServices<IHostedService>()));

            Assert.True(File.Exists(check.LockPath), "The self-check did not create its lock file.");
            Assert.True(File.Exists(Path.Combine(directory, "metadata.db")));
            Assert.True(File.Exists(Path.Combine(directory, "xl.format.json")));
            Assert.False(
                File.Exists(Path.Combine(directory, StartupSelfCheck.WriteProbeFileName)),
                "The write probe outlived the check.");

            // While the first check holds the lock, a second one on the same volume is refused.
            var error = Assert.Throws<InvalidOperationException>(() => Start(directory));
            Assert.Contains("already owns", error.Message, StringComparison.Ordinal);

            await ((IHostedService)check).StopAsync(CancellationToken.None);
            await provider.DisposeAsync();

            // The shutdown released the lock, so the same directory opens again.
            using var restarted = Start(directory);
            Assert.Single(restarted.GetServices<IHostedService>());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void UncPathIsDescribedAsANetworkPath()
    {
        Assert.Equal("is a UNC path", StartupSelfCheck.DescribeNetworkPath(@"\\server\share\s3sharp"));
        Assert.Equal("is a UNC path", StartupSelfCheck.DescribeNetworkPath("//server/share/s3sharp"));
        Assert.Null(StartupSelfCheck.DescribeNetworkPath(Path.GetTempPath()));
    }

    [Fact]
    public void UncDataDirectoryIsRefused()
    {
        if (!OperatingSystem.IsWindows())
        {
            // The refusal is user-visible where a UNC path can reach a real share; the detector
            // itself is covered on every platform by UncPathIsDescribedAsANetworkPath.
            return;
        }

        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(
            () => services.AddS3SharpStorage(
                new S3SharpStorageOptions { DataDirectory = @"\\server\share\s3sharp" }));

        Assert.Contains("network share", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(S3SharpStorageOptions.AllowNetworkDataDirectory), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SecondProcessOnTheSameMetadataVolumeIsRefused()
    {
        var directory = NewDirectory();
        try
        {
            using var first = StartupSelfCheck.Run(
                directory,
                Path.Combine(directory, "metadata.db"),
                allowNetworkDataDirectory: false);

            var services = new ServiceCollection();
            var error = Assert.Throws<InvalidOperationException>(
                () => services.AddS3SharpStorage(new S3SharpStorageOptions { DataDirectory = directory }));

            Assert.Contains("already owns", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void DataDirectoryBlockedByAFileIsRefused()
    {
        var root = NewDirectory();
        try
        {
            Directory.CreateDirectory(root);
            var blocked = Path.Combine(root, "blocked");
            File.WriteAllText(blocked, "a file, not a directory");

            var services = new ServiceCollection();
            var error = Assert.Throws<InvalidOperationException>(
                () => services.AddS3SharpStorage(new S3SharpStorageOptions { DataDirectory = blocked }));

            Assert.Contains("cannot be created", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteDirectory(root);
        }
    }

    [Fact]
    public void SelfCheckCanBeTurnedOff()
    {
        var directory = NewDirectory();
        try
        {
            using var provider = Start(
                directory,
                options => options.EnableStartupSelfCheck = false);

            Assert.Empty(provider.GetServices<IHostedService>());
            Assert.False(File.Exists(Path.Combine(directory, StartupSelfCheck.LockFileName)));
            Assert.True(File.Exists(Path.Combine(directory, "metadata.db")));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static ServiceProvider Start(string directory, Action<S3SharpStorageOptions>? configure = null)
    {
        var options = new S3SharpStorageOptions { DataDirectory = directory };
        configure?.Invoke(options);

        var services = new ServiceCollection();
        services.AddS3SharpStorage(options);
        return services.BuildServiceProvider();
    }

    private static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "s3sharp-selfcheck-" + Guid.NewGuid().ToString("N"));

    private static void DeleteDirectory(string directory)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(20);
            }
        }
    }
}
