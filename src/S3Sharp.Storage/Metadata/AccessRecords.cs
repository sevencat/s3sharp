namespace S3Sharp.Storage.Metadata;

/// <summary>Access key state, spelled exactly as the <c>access_key.status</c> CHECK values.</summary>
public enum AccessKeyStatus
{
    Enabled,
    Disabled,
}

/// <summary>One row of the <c>access_key</c> table.</summary>
public sealed record AccessKeyRecord(
    string AccessKeyId,
    string SecretAccessKey,
    AccessKeyStatus Status,
    bool IsRoot,
    string? Description,
    long CreatedAtMs,
    long? ExpiresAtMs);

/// <summary>One row of the <c>sts_session</c> table.</summary>
public sealed record StsSessionRecord(
    string SessionToken,
    string AccessKeyId,
    string SecretAccessKey,
    string ParentAccessKeyId,
    long CreatedAtMs,
    long ExpiresAtMs,
    string? PolicyJson);
