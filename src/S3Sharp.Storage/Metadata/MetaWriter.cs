using System.Threading.Channels;

namespace S3Sharp.Storage.Metadata;

/// <summary>
/// Serialises every metadata write through one background loop and commits concurrent requests
/// in as few SQLite transactions as possible.
/// </summary>
/// <remarks>
/// <para>
/// SQLite allows a single writer, so separate connections would queue on the write lock anyway.
/// Coalescing the queue into one transaction per batch amortises the commit fsync and lets a
/// burst of small writes cost one WAL append.
/// </para>
/// <para>
/// A write action may not call <see cref="EnqueueAsync"/>: it runs on the writer loop, and
/// waiting for another item would deadlock. It must not await unrelated I/O while it holds the
/// write lock either.
/// </para>
/// </remarks>
public sealed class MetaWriter : IAsyncDisposable
{
    private readonly MetadataDatabase _database;
    private readonly MetaWriterOptions _options;
    private readonly Channel<MetaWriteItem> _channel;
    private readonly Task _loop;
    private long _committedTransactions;
    private int _disposed;

    public MetaWriter(MetadataDatabase database, MetaWriterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(database);

        _database = database;
        _options = (options ?? new MetaWriterOptions()).Validate();
        _channel = Channel.CreateBounded<MetaWriteItem>(
            new BoundedChannelOptions(_options.QueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false,
            });
        _loop = Task.Run(RunAsync);
    }

    /// <summary>The number of batches committed so far; one commit per transaction.</summary>
    public long CommittedTransactionCount => Interlocked.Read(ref _committedTransactions);

    /// <summary>
    /// Queues a write and completes once the batch containing it has committed. A failed action
    /// fails only its own task; the rest of the batch still commits.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The writer has been disposed.</exception>
    public async Task EnqueueAsync(MetaWriteAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var item = new MetaWriteItem(action, cancellationToken);
        try
        {
            await _channel.Writer.WriteAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(MetaWriter));
        }

        // Deliberately not passing the token here: once the work is queued the caller should learn
        // the real outcome. Cancellation is observed by the action itself and before it starts.
        await item.Completion.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _loop.ConfigureAwait(false);
            return;
        }

        _channel.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        while (true)
        {
            var items = await ReadBatchAsync().ConfigureAwait(false);
            if (items.Count == 0)
            {
                return;
            }

            var batch = new MetaBatch(items);
            if (batch.Execute(_database))
            {
                Interlocked.Increment(ref _committedTransactions);
            }
        }
    }

    /// <summary>Reads the first item, then whatever else arrives inside the coalescing window.</summary>
    private async ValueTask<List<MetaWriteItem>> ReadBatchAsync()
    {
        var items = new List<MetaWriteItem>(_options.MaxBatchSize);
        var reader = _channel.Reader;

        if (!await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            return items;
        }

        while (items.Count < _options.MaxBatchSize && reader.TryRead(out var item))
        {
            items.Add(item);
        }

        if (items.Count >= _options.MaxBatchSize || _options.CoalescingWindow <= TimeSpan.Zero)
        {
            return items;
        }

        using var window = new CancellationTokenSource(_options.CoalescingWindow);
        try
        {
            while (items.Count < _options.MaxBatchSize)
            {
                if (!await reader.WaitToReadAsync(window.Token).ConfigureAwait(false))
                {
                    // The queue completed and is drained; the batch goes out now.
                    break;
                }

                while (items.Count < _options.MaxBatchSize && reader.TryRead(out var item))
                {
                    items.Add(item);
                }
            }
        }
        catch (OperationCanceledException) when (window.IsCancellationRequested)
        {
            // The merge window elapsed.
        }

        return items;
    }
}
