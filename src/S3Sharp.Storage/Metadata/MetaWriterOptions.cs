namespace S3Sharp.Storage.Metadata;

/// <summary>Tunes the single-writer group-commit pipeline.</summary>
public sealed class MetaWriterOptions
{
    /// <summary>
    /// How long the writer waits for more work after it has picked up the first item of a batch.
    /// Longer windows merge more concurrent requests into one transaction at the cost of latency.
    /// </summary>
    public TimeSpan CoalescingWindow { get; init; } = TimeSpan.FromMilliseconds(2);

    /// <summary>The largest number of work items executed in one transaction.</summary>
    public int MaxBatchSize { get; init; } = 128;

    /// <summary>
    /// The bounded queue length. When the writer falls behind, enqueues wait instead of growing
    /// memory without limit.
    /// </summary>
    public int QueueCapacity { get; init; } = 1024;

    internal MetaWriterOptions Validate()
    {
        if (CoalescingWindow < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(CoalescingWindow), CoalescingWindow, "The coalescing window cannot be negative.");
        }

        if (MaxBatchSize < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxBatchSize), MaxBatchSize, "A batch must hold at least one item.");
        }

        if (QueueCapacity < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(QueueCapacity), QueueCapacity, "The queue must hold at least one item.");
        }

        return this;
    }
}
