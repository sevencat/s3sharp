using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Sweeps expired rows from <c>sts_session</c> on a fixed interval so the table
/// does not grow without bound.
/// </summary>
/// <remarks>
/// The authenticator already rejects an expired token on every request, so a
/// late sweep never grants access; it only reclaims storage. The loop is a no-op
/// when no <see cref="MetadataStore"/> is registered, which keeps embedders that
/// only use the data plane from needing a metadata store.
/// </remarks>
public sealed class StsSessionCleanupService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly IOptions<S3SharpOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<StsSessionCleanupService> _logger;

    public StsSessionCleanupService(
        IServiceProvider services,
        IOptions<S3SharpOptions> options,
        TimeProvider time,
        ILogger<StsSessionCleanupService> logger)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _options.Value;
        var interval = options.StsSessionCleanupInterval;
        if (interval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                $"{nameof(S3SharpOptions.StsSessionCleanupInterval)} must be positive.");
        }

        var store = _services.GetService<MetadataStore>();
        if (store is null)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var removed = await store.DeleteExpiredStsSessionsAsync(
                    _time.GetUtcNow().ToUnixTimeMilliseconds(),
                    stoppingToken);

                if (removed > 0)
                {
                    _logger.LogInformation("Removed {Count} expired STS sessions.", removed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "An STS session sweep failed; the next sweep will retry.");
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
