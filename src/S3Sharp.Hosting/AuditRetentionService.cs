using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Trims the audit timeline on a fixed interval according to
/// <see cref="S3SharpOptions.AuditRetentionDays"/>, never dropping below
/// <see cref="S3SharpOptions.AuditRetentionKeepMinimum"/> rows.
/// </summary>
/// <remarks>
/// Off by default, so a host that never opts in keeps every event. Like the STS
/// sweep it resolves the store lazily, which lets a host without a metadata
/// volume start; with no store registered the loop is a no-op.
/// </remarks>
public sealed class AuditRetentionService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly IOptions<S3SharpOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<AuditRetentionService> _logger;

    public AuditRetentionService(
        IServiceProvider services,
        IOptions<S3SharpOptions> options,
        TimeProvider time,
        ILogger<AuditRetentionService> logger)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _options.Value;
        if (!options.EnableAuditRetention)
        {
            return;
        }

        if (options.AuditRetentionDays <= 0)
        {
            throw new InvalidOperationException(
                $"{nameof(S3SharpOptions.AuditRetentionDays)} must be positive.");
        }

        var interval = options.AuditRetentionSweepInterval;
        if (interval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"{nameof(S3SharpOptions.AuditRetentionSweepInterval)} must be positive.");
        }

        var store = _services.GetService<MetadataStore>();
        if (store is null)
        {
            return;
        }

        var windowMs = (long)TimeSpan.FromDays(options.AuditRetentionDays).TotalMilliseconds;
        var keepAtLeast = Math.Max(0, options.AuditRetentionKeepMinimum);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var beforeMs = _time.GetUtcNow().ToUniversalTime().ToUnixTimeMilliseconds() - windowMs;
                var removed = await store.TrimAuditEventsAsync(beforeMs, keepAtLeast, stoppingToken);

                if (removed > 0)
                {
                    _logger.LogInformation(
                        "Trimmed {Count} audit events older than {Days} days.",
                        removed,
                        options.AuditRetentionDays);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "An audit retention sweep failed; the next sweep will retry.");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
