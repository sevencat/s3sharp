using System.Globalization;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using S3Sharp.Protocol.S3.Serialization;

namespace S3Sharp.Hosting;

/// <summary>
/// Caps how many S3 data-plane requests the host serves at once. Overflow is
/// answered with <c>503 SlowDown</c> and a <c>Retry-After</c> hint, the shape S3
/// clients already back off on.
/// </summary>
/// <remarks>
/// A permit is held for the whole request, so a transfer that has started is
/// never cut off when the limit is reached — the limit only decides admission.
/// Waiting for a slot is bounded by <see cref="S3DataPlaneRateLimitOptions.QueueTimeout"/>.
/// </remarks>
internal sealed class S3DataPlaneRateLimit
{
    private readonly S3DataPlaneRateLimitOptions _options;
    private readonly SemaphoreSlim? _gate;
    private readonly string _retryAfter;

    public S3DataPlaneRateLimit(IOptions<S3SharpOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value.DataPlaneRateLimit;

        var seconds = Math.Max(1, (int)Math.Ceiling(_options.RetryAfter.TotalSeconds));
        _retryAfter = seconds.ToString(CultureInfo.InvariantCulture);

        if (_options.Enabled)
        {
            var permitLimit = Math.Max(1, _options.MaxConcurrentRequests);
            _gate = new SemaphoreSlim(permitLimit, permitLimit);
        }
    }

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        if (_gate is null)
        {
            await next(context);
            return;
        }

        bool admitted;
        try
        {
            admitted = await _gate.WaitAsync(_options.QueueTimeout, context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The client gave up while queued; there is nobody left to answer.
            return;
        }

        if (!admitted)
        {
            context.Response.Headers[HeaderNames.RetryAfter] = _retryAfter;
            await S3SharpErrors.WriteAsync(
                context,
                new S3Error(
                    S3ErrorCodes.SlowDown,
                    "Please reduce your request rate.",
                    RequestId: Guid.NewGuid().ToString("N")));
            return;
        }

        try
        {
            await next(context);
        }
        finally
        {
            _gate.Release();
        }
    }
}
