namespace S3Sharp.Hosting.Console;

/// <summary>
/// Failed sign-in counter keyed by user name and remote address. State lives in
/// this process only: the console is a single-process service, and a restart
/// clearing the counters is an acceptable trade for not adding a table.
/// </summary>
internal sealed class ConsoleLoginThrottle
{
    private readonly Dictionary<string, Queue<long>> _failures = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    public ConsoleLoginThrottle(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <summary>
    /// Returns how long the caller must still wait, or <see langword="null"/>
    /// when another attempt is allowed right now.
    /// </summary>
    public TimeSpan? RetryAfter(string name, string? remoteAddress, S3SharpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        lock (_gate)
        {
            var key = Key(name, remoteAddress);
            if (!_failures.TryGetValue(key, out var attempts))
            {
                return null;
            }

            Prune(attempts, options);
            if (attempts.Count < MaxAttempts(options))
            {
                return null;
            }

            var remainingMs = attempts.Peek() + (long)options.ConsoleLoginLockout.TotalMilliseconds - Now();
            return remainingMs > 0 ? TimeSpan.FromMilliseconds(remainingMs) : null;
        }
    }

    public void RecordFailure(string name, string? remoteAddress, S3SharpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        lock (_gate)
        {
            var key = Key(name, remoteAddress);
            if (!_failures.TryGetValue(key, out var attempts))
            {
                attempts = new Queue<long>();
                _failures[key] = attempts;
            }

            attempts.Enqueue(Now());
            Prune(attempts, options);

            // Keep the newest entry even when the window is shorter than the
            // lockout, otherwise a constantly-attacked name would never lock.
            if (attempts.Count > MaxAttempts(options))
            {
                attempts.Dequeue();
            }
        }
    }

    public void Clear(string name, string? remoteAddress)
    {
        lock (_gate)
        {
            _failures.Remove(Key(name, remoteAddress));
        }
    }

    private static int MaxAttempts(S3SharpOptions options) => Math.Max(1, options.ConsoleLoginMaxAttempts);

    private void Prune(Queue<long> attempts, S3SharpOptions options)
    {
        var cutoff = Now() - (long)options.ConsoleLoginLockout.TotalMilliseconds;
        while (attempts.Count > 0 && attempts.Peek() <= cutoff)
        {
            attempts.Dequeue();
        }
    }

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private static string Key(string name, string? remoteAddress) =>
        name + "\n" + (remoteAddress ?? string.Empty);
}
