using Microsoft.Extensions.Hosting;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Wires the standalone storage stack: one SQLite metadata database, one object
/// directory under the data directory, and the object store that writes to it.
/// </summary>
/// <remarks>
/// Registration performs the one-time I/O — the startup self-check, directory
/// creation, migration, root adoption and optional root-key seeding — so a
/// misconfigured data directory fails at startup rather than on the first request.
/// The self-check also takes the single-instance lock, which the host releases on
/// shutdown; the metadata store is the single owner of disposal: the container
/// drains its writer and closes the database when the host shuts down.
/// </remarks>
public static class S3SharpStorageExtensions
{
    public static IServiceCollection AddS3SharpStorage(this IServiceCollection services)
    {
        return services.AddS3SharpStorage(_ => { });
    }

    public static IServiceCollection AddS3SharpStorage(
        this IServiceCollection services,
        Action<S3SharpStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var options = new S3SharpStorageOptions();
        configure(options);
        return services.AddS3SharpStorage(options);
    }

    public static IServiceCollection AddS3SharpStorage(
        this IServiceCollection services,
        S3SharpStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var dataDirectory = Path.GetFullPath(options.DataDirectory);
        var metadataPath = options.MetadataFilePath;

        StartupSelfCheck? selfCheck = null;
        try
        {
            if (options.EnableStartupSelfCheck)
            {
                selfCheck = StartupSelfCheck.Run(
                    dataDirectory,
                    metadataPath,
                    options.AllowNetworkDataDirectory);
            }
            else
            {
                Directory.CreateDirectory(dataDirectory);
            }

            var database = new MetadataDatabase(metadataPath);
            database.Migrate();

            var store = new MetadataStore(
                database,
                new MetaWriterOptions { CoalescingWindow = options.MetaWriterCoalescingWindow });

            if (!string.IsNullOrWhiteSpace(options.BootstrapAccessKeyId))
            {
                SeedRootKey(store, options.BootstrapAccessKeyId!, options.BootstrapSecretAccessKey!);
            }

            services.AddSingleton(database);
            services.AddSingleton(store);
            services.AddSingleton<IMetadataStore>(provider => provider.GetRequiredService<MetadataStore>());
            services.AddSingleton(new XlObjectStore(dataDirectory, store));

            if (selfCheck is not null)
            {
                // Hosted so the host stops it — and with it releases the single-instance lock —
                // on shutdown; the factory registration also lets a plain container that never
                // started a host dispose the lock with the provider.
                services.AddSingleton(selfCheck);
                services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<StartupSelfCheck>());
            }

            return services;
        }
        catch
        {
            selfCheck?.Dispose();
            throw;
        }
    }

    private static void SeedRootKey(MetadataStore store, string accessKeyId, string secretAccessKey)
    {
        var existing = store.FindAccessKeyAsync(accessKeyId).GetAwaiter().GetResult();
        if (existing is not null)
        {
            return;
        }

        store.PutAccessKeyAsync(
                new AccessKeyRecord(
                    accessKeyId,
                    secretAccessKey,
                    AccessKeyStatus.Enabled,
                    IsRoot: true,
                    "bootstrap",
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ExpiresAtMs: null))
            .GetAwaiter()
            .GetResult();
    }
}
