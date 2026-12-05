using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using S3Sharp.Hosting;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// The cleanup loop only deletes rows that are already past their expiry. It
/// must not require a metadata store, so embedders that never use STS are
/// unaffected.
/// </summary>
public sealed class StsSessionCleanupServiceTests : IAsyncLifetime
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-sts-cleanup-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;

    public StsSessionCleanupServiceTests()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                await Task.Delay(20);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(20);
            }
        }
    }

    [Fact]
    public async Task WithoutAStoreTheLoopIsANoOp()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var service = Create(
            provider,
            new S3SharpOptions { StsSessionCleanupInterval = TimeSpan.FromMilliseconds(10) });

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AStartedLoopRemovesOnlyExpiredSessions()
    {
        var now = DateTimeOffset.UtcNow;
        await _store.CreateStsSessionAsync(Session("expired", now.AddMinutes(-1)));
        await _store.CreateStsSessionAsync(Session("live", now.AddHours(1)));

        await using var provider = new ServiceCollection().AddSingleton(_store).BuildServiceProvider();
        var service = Create(
            provider,
            new S3SharpOptions { StsSessionCleanupInterval = TimeSpan.FromMilliseconds(10) });

        await service.StartAsync(CancellationToken.None);
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                if (await _store.FindStsSessionAsync("expired") is null)
                {
                    break;
                }

                await Task.Delay(25);
            }
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Null(await _store.FindStsSessionAsync("expired"));
        Assert.NotNull(await _store.FindStsSessionAsync("live"));
    }

    private static StsSessionRecord Session(string token, DateTimeOffset expiresAt) =>
        new(
            token,
            "ASIA" + token.ToUpperInvariant(),
            "secret",
            "parent",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            expiresAt.ToUnixTimeMilliseconds(),
            PolicyJson: null);

    private static StsSessionCleanupService Create(IServiceProvider provider, S3SharpOptions options) =>
        new(
            provider,
            Options.Create(options),
            TimeProvider.System,
            NullLogger<StsSessionCleanupService>.Instance);
}
