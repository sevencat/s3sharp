using S3Sharp.Hosting.Console;
using S3Sharp.Protocol.S3.Routing;

namespace S3Sharp.Hosting;

public sealed class S3SharpOptions
{
    /// <summary>
    /// How a request host and path map onto buckets and keys. The defaults keep
    /// every request path-style; set <see cref="S3AddressingOptions.DomainSuffix"/>
    /// to serve <c>bucket.example.com</c> virtual-hosted requests as well.
    /// </summary>
    public S3AddressingOptions Addressing { get; set; } = new();

    /// <summary>
    /// Header used to force the STS branch. Its <c>sts</c> value selects STS;
    /// any other value is ignored and the request is routed by shape. It never
    /// grants access — each branch verifies its own signature.
    /// </summary>
    public string ApiHeaderName { get; set; } = "X-S3Sharp-Api";

    /// <summary>
    /// Path prefixes owned by the host or the console API that must never be
    /// captured by the S3 catch-all branch. Matching is segment-aware, so
    /// reserving <c>/api</c> still leaves a bucket literally named <c>api</c>
    /// reachable below it. The admin UI and console API mount points are
    /// reserved automatically. An embedder adds its own.
    /// </summary>
    public IList<string> ReservedPathPrefixes { get; set; } = new List<string> { "/api" };

    /// <summary>
    /// Admission control for the S3 data plane. Off by default; when enabled,
    /// requests beyond the limit wait at most
    /// <see cref="S3DataPlaneRateLimitOptions.QueueTimeout"/> and are then
    /// answered with <c>503 SlowDown</c>. The STS and console branches are not
    /// affected.
    /// </summary>
    public S3DataPlaneRateLimitOptions DataPlaneRateLimit { get; set; } = new();

    /// <summary>Pause between sweeps of expired STS sessions.</summary>
    /// <remarks>
    /// Expired sessions are already rejected per request; the sweep only
    /// reclaims their rows.
    /// </remarks>
    public TimeSpan StsSessionCleanupInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Mount point of the console UI. The document is embedded in the hosting
    /// assembly; without it the route answers 404.
    /// </summary>
    public string AdminUiPath { get; set; } = "/s3/admin";

    /// <summary>
    /// Mount point of the console API. The whole prefix is reserved from the S3
    /// data plane.
    /// </summary>
    public string ConsolePath { get; set; } = "/api/console";

    /// <summary>
    /// Absolute lifetime of a console session cookie, clamped to 1..24 hours at
    /// sign-in.
    /// </summary>
    public int ConsoleSessionHours { get; set; } = 8;

    /// <summary>
    /// Accounts standalone mode authenticates against. Empty means login answers
    /// 503 rather than silently accepting anything.
    /// </summary>
    public IList<ConsoleUserOptions> ConsoleUsers { get; set; } = new List<ConsoleUserOptions>();

    /// <summary>Failed sign-ins allowed per user name and remote address before lockout.</summary>
    public int ConsoleLoginMaxAttempts { get; set; } = 5;

    /// <summary>How long a locked-out user name and address pair must wait.</summary>
    public TimeSpan ConsoleLoginLockout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Delay applied to every failed sign-in, in addition to lockout.</summary>
    public TimeSpan ConsoleLoginFailureDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Origin embedded in presigned URLs, for a deployment behind a reverse
    /// proxy. <see langword="null"/> uses the request's own scheme and host.
    /// </summary>
    public string? ConsolePublicOrigin { get; set; }

    /// <summary>
    /// Trims the audit timeline on a fixed interval. Off by default, which keeps
    /// every event for as long as the metadata volume lives.
    /// </summary>
    public bool EnableAuditRetention { get; set; }

    /// <summary>
    /// Events older than this many days become eligible for trimming. The
    /// console's <c>audit/verify</c> keeps working afterwards; it only checks
    /// the rows that remain.
    /// </summary>
    public int AuditRetentionDays { get; set; } = 90;

    /// <summary>
    /// The newest events are kept even when they fall outside the retention
    /// window, so a quiet host never loses its whole timeline.
    /// </summary>
    public int AuditRetentionKeepMinimum { get; set; } = 1000;

    /// <summary>Pause between audit trim passes.</summary>
    public TimeSpan AuditRetentionSweepInterval { get; set; } = TimeSpan.FromHours(1);
}
