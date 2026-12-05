using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using S3Sharp.Hosting;
using S3Sharp.Protocol.S3.Serialization;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Exercises the admission gate on its own: a permit is taken before the next
/// middleware runs and released only when the request finishes, and a request
/// that cannot get one leaves with <c>503 SlowDown</c>.
/// </summary>
public sealed class DataPlaneRateLimitTests
{
    [Fact]
    public async Task RateLimit_RejectsWhenEveryPermitIsBusy()
    {
        var limiter = Create(maxConcurrent: 1, queueTimeout: TimeSpan.Zero);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = limiter.InvokeAsync(
            Context(),
            _ =>
            {
                firstEntered.TrySetResult();
                return release.Task;
            });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var rejected = Context();
        var reachedNext = false;
        await limiter.InvokeAsync(
            rejected,
            _ =>
            {
                reachedNext = true;
                return Task.CompletedTask;
            });

        Assert.False(reachedNext);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, rejected.Response.StatusCode);
        Assert.Equal("1", rejected.Response.Headers["Retry-After"].ToString());
        Assert.Equal(
            S3ErrorCodes.SlowDown,
            XDocument.Parse(BodyOf(rejected)).Root!.Element("Code")!.Value);

        release.TrySetResult();
        await first;
    }

    [Fact]
    public async Task RateLimit_DisabledInvokesTheNextMiddleware()
    {
        var limiter = Create(enabled: false, maxConcurrent: 1);

        var reachedNext = 0;
        await Task.WhenAll(
            limiter.InvokeAsync(Context(), _ =>
            {
                Interlocked.Increment(ref reachedNext);
                return Task.CompletedTask;
            }),
            limiter.InvokeAsync(Context(), _ =>
            {
                Interlocked.Increment(ref reachedNext);
                return Task.CompletedTask;
            }));

        Assert.Equal(2, reachedNext);
    }

    [Fact]
    public async Task RateLimit_QueuedRequestIsAdmittedAfterASlotFrees()
    {
        var limiter = Create(maxConcurrent: 1, queueTimeout: TimeSpan.FromSeconds(10));
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = limiter.InvokeAsync(
            Context(),
            _ =>
            {
                firstEntered.TrySetResult();
                return release.Task;
            });

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = limiter.InvokeAsync(
            Context(),
            _ =>
            {
                secondEntered.TrySetResult();
                return Task.CompletedTask;
            });

        // A permit is only free once the first request finishes; until then the
        // second one waits instead of being rejected.
        Assert.False(secondEntered.Task.IsCompleted);

        release.TrySetResult();
        await first;
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static S3DataPlaneRateLimit Create(
        bool enabled = true,
        int maxConcurrent = 1,
        TimeSpan? queueTimeout = null)
        => new(Options.Create(new S3SharpOptions
        {
            DataPlaneRateLimit = new S3DataPlaneRateLimitOptions
            {
                Enabled = enabled,
                MaxConcurrentRequests = maxConcurrent,
                QueueTimeout = queueTimeout ?? TimeSpan.Zero,
                RetryAfter = TimeSpan.FromSeconds(1),
            },
        }));

    private static DefaultHttpContext Context()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string BodyOf(DefaultHttpContext context)
        => System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
}
