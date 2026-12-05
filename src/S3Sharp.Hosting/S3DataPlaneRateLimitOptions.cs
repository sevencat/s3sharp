namespace S3Sharp.Hosting;

/// <summary>
/// Admission control for the S3 data plane. Off by default, so a host that does
/// not opt in keeps serving every request it receives.
/// </summary>
public sealed class S3DataPlaneRateLimitOptions
{
    /// <summary>Enables the limit. When off the other members are ignored.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Requests the data plane serves at the same time; a value below one is
    /// treated as one. Backup and heal traffic counts here too because it
    /// reaches the same dispatcher.
    /// </summary>
    public int MaxConcurrentRequests { get; set; } = 64;

    /// <summary>
    /// How long a request may wait for a free slot before the host answers
    /// <c>503 SlowDown</c>. <see cref="TimeSpan.Zero"/> rejects immediately,
    /// which suits S3 clients that already retry on their own.
    /// </summary>
    public TimeSpan QueueTimeout { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Value of the <c>Retry-After</c> header sent with a rejection, rounded up
    /// to whole seconds. Clients such as the AWS SDKs and mc honour it verbatim.
    /// </summary>
    public TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(1);
}
