namespace S3Sharp.Storage.Metadata;

/// <summary>One row of the <c>audit_event</c> table.</summary>
/// <param name="Id">The AUTOINCREMENT id; <see langword="null"/> for an event that is not yet inserted.</param>
public sealed record AuditEventRecord(
    long? Id,
    long OccurredAtMs,
    string? Actor,
    string Action,
    string? Bucket,
    string? Key,
    int? StatusCode,
    string? RemoteAddress,
    string? DetailJson);
