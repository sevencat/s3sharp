namespace S3Sharp.Storage.Metadata;

/// <summary>One row of the <c>bucket_policy</c> table.</summary>
public sealed record BucketPolicyRecord(string Bucket, string Document, long UpdatedAtMs);

/// <summary>One row of the <c>lifecycle_rule</c> table.</summary>
/// <param name="Enabled">Maps to the <c>status</c> column, which only allows Enabled or Disabled.</param>
public sealed record LifecycleRuleRecord(
    string Bucket,
    string RuleId,
    bool Enabled,
    string FilterPrefix,
    int? ExpirationDays,
    string Document,
    long UpdatedAtMs);

/// <summary>One row of the <c>setting</c> table.</summary>
public sealed record SettingRecord(string Name, string Value, long UpdatedAtMs);
