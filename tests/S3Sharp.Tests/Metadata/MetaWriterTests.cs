using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Metadata;

public sealed class MetaWriterTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-metawriter-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;

    public MetaWriterTests()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
    }

    public void Dispose()
    {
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
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(20);
            }
        }
    }

    [Fact]
    public async Task EnqueueAsync_CompletesOnlyAfterTheBatchCommits()
    {
        await using var writer = new MetaWriter(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var write = writer.EnqueueAsync(context =>
        {
            InsertSetting(context, "gated");
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        });

        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

            // The action has run but the batch is still open, so the row is not visible elsewhere.
            Assert.False(write.IsCompleted);
            Assert.Equal(0L, CountSettings());
        }
        finally
        {
            release.Set();
        }

        await write.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1L, CountSettings());
        Assert.Equal(1L, writer.CommittedTransactionCount);
    }

    [Fact]
    public async Task ConcurrentWrites_AreCoalescedIntoFarFewerTransactions()
    {
        await using var writer = new MetaWriter(
            _database,
            new MetaWriterOptions
            {
                CoalescingWindow = TimeSpan.FromMilliseconds(50),
                MaxBatchSize = 256,
                QueueCapacity = 1024,
            });

        var writes = new Task[200];
        for (var i = 0; i < writes.Length; i++)
        {
            var name = "key-" + i.ToString(CultureInfo.InvariantCulture);
            writes[i] = writer.EnqueueAsync(context => InsertSetting(context, name));
        }

        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(200L, CountSettings());
        Assert.InRange(writer.CommittedTransactionCount, 1L, 50L);
    }

    [Fact]
    public async Task FailedWrite_RollsBackOnlyItsOwnChanges()
    {
        await using var writer = new MetaWriter(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(50) });

        var first = writer.EnqueueAsync(context => InsertSetting(context, "before"));
        var failing = writer.EnqueueAsync(context =>
        {
            InsertSetting(context, "partial");
            throw new InvalidOperationException("boom");
        });
        var last = writer.EnqueueAsync(context => InsertSetting(context, "after"));

        await Task.WhenAll(first, last).WaitAsync(TimeSpan.FromSeconds(10));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => failing);

        Assert.Equal("boom", exception.Message);
        Assert.Equal(new[] { "after", "before" }, ReadSettingNames());
        Assert.Equal(1L, writer.CommittedTransactionCount);
    }

    [Fact]
    public async Task WriteCancelledBeforeItStarts_IsSkipped()
    {
        await using var writer = new MetaWriter(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = writer.EnqueueAsync(context =>
        {
            InsertSetting(context, "first");
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        });

        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        using var cancellation = new CancellationTokenSource();
        var second = writer.EnqueueAsync(context => InsertSetting(context, "skipped"), cancellation.Token);
        cancellation.Cancel();
        release.Set();

        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        Assert.Equal(new[] { "first" }, ReadSettingNames());
    }

    [Fact]
    public async Task EnqueueAsync_WithAnAlreadyCancelledToken_WritesNothing()
    {
        await using var writer = new MetaWriter(_database);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => writer.EnqueueAsync(context => InsertSetting(context, "never"), cancellation.Token));

        Assert.Equal(0L, CountSettings());

        await writer.EnqueueAsync(context => InsertSetting(context, "after"));
        Assert.Equal(1L, CountSettings());
    }

    [Fact]
    public async Task MaxBatchSize_LimitsEachTransaction()
    {
        await using var writer = new MetaWriter(
            _database,
            new MetaWriterOptions
            {
                CoalescingWindow = TimeSpan.FromMilliseconds(250),
                MaxBatchSize = 5,
                QueueCapacity = 32,
            });

        var transactionSizes = new ConcurrentDictionary<SqliteTransaction, int>();
        var writes = new Task[12];
        for (var i = 0; i < writes.Length; i++)
        {
            var name = "limited-" + i.ToString(CultureInfo.InvariantCulture);
            writes[i] = writer.EnqueueAsync(context =>
            {
                transactionSizes.AddOrUpdate(context.Transaction, 1, static (_, count) => count + 1);
                InsertSetting(context, name);
            });
        }

        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(12L, CountSettings());
        Assert.Equal(12, transactionSizes.Values.Sum());
        Assert.All(transactionSizes.Values, count => Assert.InRange(count, 1, 5));
    }

    [Fact]
    public async Task DisposeAsync_DrainsQueuedWrites()
    {
        var writer = new MetaWriter(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(50) });

        var writes = new Task[20];
        for (var i = 0; i < writes.Length; i++)
        {
            var name = "drained-" + i.ToString(CultureInfo.InvariantCulture);
            writes[i] = writer.EnqueueAsync(context => InsertSetting(context, name));
        }

        await writer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(20L, CountSettings());
    }

    [Fact]
    public async Task EnqueueAsync_AfterDisposeAsync_ThrowsObjectDisposedException()
    {
        var writer = new MetaWriter(_database);
        await writer.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => writer.EnqueueAsync(context => InsertSetting(context, "late")));
    }

    [Fact]
    public async Task EnqueueAsync_RejectsANullAction()
    {
        await using var writer = new MetaWriter(_database);

        await Assert.ThrowsAsync<ArgumentNullException>(() => writer.EnqueueAsync(null!));
    }

    [Theory]
    [InlineData(-1, 10, 10)]
    [InlineData(10, 0, 10)]
    [InlineData(10, 10, 0)]
    public void Constructor_RejectsInvalidOptions(int windowMilliseconds, int maxBatchSize, int queueCapacity)
    {
        var options = new MetaWriterOptions
        {
            CoalescingWindow = TimeSpan.FromMilliseconds(windowMilliseconds),
            MaxBatchSize = maxBatchSize,
            QueueCapacity = queueCapacity,
        };

        Assert.Throws<ArgumentOutOfRangeException>(() => new MetaWriter(_database, options));
    }

    private static void InsertSetting(MetaWriteContext context, string name)
    {
        using var command = context.Connection.CreateCommand();
        command.Transaction = context.Transaction;
        command.CommandText =
            "INSERT INTO setting (name, value, updated_at_ms) VALUES ($name, 'value', 0)";
        command.Parameters.AddWithValue("$name", name);
        command.ExecuteNonQuery();
    }

    private long CountSettings()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM setting";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private string[] ReadSettingNames()
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM setting ORDER BY name";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names.ToArray();
    }
}
