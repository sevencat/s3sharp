namespace S3Sharp.Protocol.S3.Sts;

/// <summary>The STS Query API actions this server implements.</summary>
public enum StsAction
{
    AssumeRole,
    GetSessionToken,
    GetCallerIdentity,
}

/// <summary>The limits AWS documents for the two supported actions.</summary>
public static class StsLimits
{
    public const int DefaultDurationSeconds = 3600;

    public const int AssumeRoleMinDurationSeconds = 900;
    public const int AssumeRoleMaxDurationSeconds = 43200;

    public const int GetSessionTokenMinDurationSeconds = 900;
    public const int GetSessionTokenMaxDurationSeconds = 129600;

    public const int MinRoleSessionNameLength = 2;
    public const int MaxRoleSessionNameLength = 64;

    public const int MaxPolicyLength = 2048;
}

/// <summary>
/// A validated STS request. <see cref="RoleArn"/> is kept for wire compatibility
/// but ignored: the caller's identity is always the static access key that signed
/// the request. <see cref="Policy"/> is set for <c>AssumeRole</c> only; it is the
/// session policy that later has to intersect with the parent key's policy.
/// </summary>
public sealed record StsRequest(
    StsAction Action,
    string? RoleArn,
    string RoleSessionName,
    int DurationSeconds,
    string? Policy,
    string? SerialNumber = null,
    string? TokenCode = null);

/// <summary>The credentials STS hands back for one session.</summary>
public sealed record StsCredentials(
    string AccessKeyId,
    string SecretAccessKey,
    string SessionToken,
    DateTimeOffset Expiration);
