using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using S3Sharp.Hosting;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Runs the retention loop against a real metadata store: a sweep removes what
/// fell out of the window, keeps what did not, and does nothing at all while the
/// option is off.
/// </summary>
public sealed class AuditRetentionServiceTests : IAsyncLifetime
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-auditretention-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;
    private readonly ServiceProvider _provider;

    public AuditRetentionServiceTests()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });
        _provider = new ServiceCollection().AddSingleton(_store).BuildServiceProvider();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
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
    public async Task AuditRetention_ServiceTrimsExpiredRowsOnItsOwn()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var recent = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, nowMs, "seed", "Recent", null, null, 200, null, null));
        await _store.AppendAuditEventAsync(
            new AuditEventRecord(
                null,
                nowMs - (long)TimeSpan.FromDays(40).TotalMilliseconds,
                "seed",
                "Expired",
                null,
                null,
                200,
                null,
                null));

        var service = Create(enabled: true, days: 30, keepMinimum: 0);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitForAsync(
                async () => (await _store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue)).Count == 1);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        var rows = await _store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue);
        Assert.Equal(recent, Assert.Single(rows).Id);
    }

    [Fact]
    public async Task AuditRetention_DisabledServiceLeavesRowsAlone()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await _store.AppendAuditEventAsync(
            new AuditEventRecord(
                null,
                nowMs - (long)TimeSpan.FromDays(40).TotalMilliseconds,
                "seed",
                "Expired",
                null,
                null,
                200,
                null,
                null));

        var service = Create(enabled: false, days: 30, keepMinimum: 0);
        await service.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await service.StopAsync(CancellationToken.None);

        Assert.Single(await _store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue));
    }

    private AuditRetentionService Create(bool enabled, int days, int keepMinimum)
        => new(
            _provider,
            Options.Create(new S3SharpOptions
            {
                EnableAuditRetention = enabled,
                AuditRetentionDays = days,
                AuditRetentionKeepMinimum = keepMinimum,
                AuditRetentionSweepInterval = TimeSpan.FromMilliseconds(10),
            }),
            TimeProvider.System,
            NullLogger<AuditRetentionService>.Instance);

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("The retention sweep did not run in time.");
    }
}
