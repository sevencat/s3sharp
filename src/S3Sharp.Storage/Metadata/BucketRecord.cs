namespace S3Sharp.Storage.Metadata;

/// <summary>Bucket versioning state, spelled exactly as the <c>bucket.versioning</c> CHECK values.</summary>
public enum BucketVersioning
{
    Off,
    Enabled,
    Suspended,
}

/// <summary>One row of the <c>bucket</c> table.</summary>
public sealed record BucketRecord(
    string Name,
    string OwnerId,
    long CreatedAtMs,
    BucketVersioning Versioning,
    bool ObjectLockEnabled);
