namespace S3Sharp.Storage.Metadata;

/// <summary>
/// Bucket and object metadata access on top of <see cref="MetadataDatabase"/> and
/// <see cref="MetaWriter"/>.
/// </summary>
/// <remarks>
/// The database must be migrated before a store is used. Reads take a short-lived connection;
/// writes go through the shared writer so concurrent mutations coalesce into few transactions.
/// </remarks>
public interface IMetadataStore
{
    /// <summary>Inserts a new bucket.</summary>
    /// <exception cref="MetadataConflictException">A bucket with the same name already exists.</exception>
    Task CreateBucketAsync(BucketRecord bucket, CancellationToken cancellationToken = default);

    /// <summary>Returns the bucket, or <see langword="null"/> when it does not exist.</summary>
    Task<BucketRecord?> FindBucketAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Lists every bucket in UTF-8 name order.</summary>
    Task<IReadOnlyList<BucketRecord>> ListBucketsAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes an empty bucket.</summary>
    /// <exception cref="MetadataNotFoundException">The bucket does not exist.</exception>
    /// <exception cref="MetadataConflictException">The bucket still holds objects or multipart uploads.</exception>
    Task DeleteBucketAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts one object version. When <see cref="ObjectRecord.IsLatest"/> is set, the previous
    /// current version of the same key stops being latest in the same transaction.
    /// </summary>
    /// <exception cref="MetadataNotFoundException">The bucket does not exist.</exception>
    Task PutObjectAsync(ObjectRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns one version, or the current version when <paramref name="versionId"/> is
    /// <see langword="null"/>. Delete markers are returned as well; callers inspect
    /// <see cref="ObjectRecord.IsDeleteMarker"/>.
    /// </summary>
    Task<ObjectRecord?> FindObjectAsync(
        string bucket,
        string key,
        string? versionId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes one version. When it was the current version, the next most recent version of the
    /// same key becomes current. Returns <see langword="false"/> when the version does not exist.
    /// </summary>
    Task<bool> DeleteObjectVersionAsync(
        string bucket,
        string key,
        string versionId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists current object versions with prefix, delimiter and continuation semantics.</summary>
    /// <exception cref="MetadataNotFoundException">The bucket does not exist.</exception>
    /// <exception cref="MetadataTokenException">The continuation token is malformed.</exception>
    Task<ObjectListing> ListObjectsAsync(
        string bucket,
        ListObjectsOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every version row of a bucket, including delete markers and superseded versions,
    /// ordered by key and then newest first within each key.
    /// </summary>
    /// <param name="bucket">The bucket to scan.</param>
    /// <param name="prefix">Only keys with this byte prefix are returned.</param>
    /// <param name="maxKeys">Maximum rows returned; values above 1000 are clamped, zero returns none.</param>
    /// <exception cref="MetadataNotFoundException">The bucket does not exist.</exception>
    Task<IReadOnlyList<ObjectRecord>> ListObjectVersionsAsync(
        string bucket,
        string? prefix = null,
        int maxKeys = 1000,
        CancellationToken cancellationToken = default);

    /// <summary>Starts a multipart upload.</summary>
    /// <exception cref="MetadataNotFoundException">The bucket does not exist.</exception>
    /// <exception cref="MetadataConflictException">The upload id is already in use.</exception>
    Task CreateMultipartUploadAsync(MultipartUploadRecord upload, CancellationToken cancellationToken = default);

    /// <summary>Returns an upload, or <see langword="null"/> when it does not exist.</summary>
    Task<MultipartUploadRecord?> FindMultipartUploadAsync(
        string uploadId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists in-progress uploads for a bucket, optionally filtered by key prefix.</summary>
    Task<IReadOnlyList<MultipartUploadRecord>> ListMultipartUploadsAsync(
        string bucket,
        string? prefix = null,
        CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces one uploaded part.</summary>
    /// <exception cref="MetadataNotFoundException">The upload does not exist.</exception>
    Task PutMultipartPartAsync(MultipartPartRecord part, CancellationToken cancellationToken = default);

    /// <summary>Lists every part of an upload in part-number order.</summary>
    /// <exception cref="MetadataNotFoundException">The upload does not exist.</exception>
    Task<IReadOnlyList<MultipartPartRecord>> ListMultipartPartsAsync(
        string uploadId,
        CancellationToken cancellationToken = default);

    /// <summary>Aborts an upload; its parts are removed by the cascade.</summary>
    /// <exception cref="MetadataNotFoundException">The upload does not exist.</exception>
    Task AbortMultipartUploadAsync(string uploadId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes an upload: validates the requested parts, derives the object size and multipart
    /// ETag, inserts the object version and removes the upload. The payload file is not assembled.
    /// </summary>
    /// <param name="partNumbers">The parts to include, strictly ascending.</param>
    /// <param name="versionId">The version id of the resulting object.</param>
    /// <param name="blobPath">Where the assembler wrote the payload, if anywhere.</param>
    /// <param name="completedAtMs">Last-modified timestamp for the object.</param>
    /// <exception cref="MetadataNotFoundException">The upload does not exist.</exception>
    /// <exception cref="MetadataConflictException">A requested part is missing or has a non-MD5 ETag.</exception>
    Task<ObjectRecord> CompleteMultipartUploadAsync(
        string uploadId,
        IReadOnlyList<int> partNumbers,
        string versionId,
        string? blobPath,
        long completedAtMs,
        CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces an access key.</summary>
    Task PutAccessKeyAsync(AccessKeyRecord key, CancellationToken cancellationToken = default);

    /// <summary>Returns an access key, or <see langword="null"/> when it does not exist.</summary>
    Task<AccessKeyRecord?> FindAccessKeyAsync(
        string accessKeyId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists every access key ordered by id.</summary>
    Task<IReadOnlyList<AccessKeyRecord>> ListAccessKeysAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes an access key; returns <see langword="false"/> when it does not exist.</summary>
    Task<bool> DeleteAccessKeyAsync(string accessKeyId, CancellationToken cancellationToken = default);

    /// <summary>Inserts a temporary STS session.</summary>
    /// <exception cref="MetadataConflictException">The session token is already in use.</exception>
    Task CreateStsSessionAsync(StsSessionRecord session, CancellationToken cancellationToken = default);

    /// <summary>Returns an STS session, or <see langword="null"/> when it does not exist.</summary>
    Task<StsSessionRecord?> FindStsSessionAsync(
        string sessionToken,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes one session; returns <see langword="false"/> when the token does not exist.</summary>
    Task<bool> DeleteStsSessionAsync(string sessionToken, CancellationToken cancellationToken = default);

    /// <summary>Deletes sessions whose expiry is at or before <paramref name="nowMs"/>; returns the count.</summary>
    Task<int> DeleteExpiredStsSessionsAsync(long nowMs, CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces the policy of a bucket.</summary>
    /// <exception cref="MetadataNotFoundException">The bucket does not exist.</exception>
    Task PutBucketPolicyAsync(BucketPolicyRecord policy, CancellationToken cancellationToken = default);

    /// <summary>Returns a bucket policy, or <see langword="null"/> when none is set.</summary>
    Task<BucketPolicyRecord?> FindBucketPolicyAsync(
        string bucket,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a bucket policy; returns <see langword="false"/> when none was set.</summary>
    Task<bool> DeleteBucketPolicyAsync(string bucket, CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces a lifecycle rule, keyed by bucket and rule id.</summary>
    /// <exception cref="MetadataNotFoundException">The bucket does not exist.</exception>
    Task PutLifecycleRuleAsync(LifecycleRuleRecord rule, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces every lifecycle rule of a bucket in one transaction: the existing rows are deleted
    /// and <paramref name="rules"/> inserted, so readers never observe a half-updated set.
    /// </summary>
    /// <exception cref="MetadataNotFoundException">The bucket does not exist.</exception>
    Task ReplaceLifecycleRulesAsync(
        string bucket,
        IReadOnlyList<LifecycleRuleRecord> rules,
        CancellationToken cancellationToken = default);

    /// <summary>Lists a bucket's lifecycle rules ordered by rule id.</summary>
    Task<IReadOnlyList<LifecycleRuleRecord>> ListLifecycleRulesAsync(
        string bucket,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a lifecycle rule; returns <see langword="false"/> when it does not exist.</summary>
    Task<bool> DeleteLifecycleRuleAsync(
        string bucket,
        string ruleId,
        CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces a setting.</summary>
    Task SetSettingAsync(
        string name,
        string value,
        long updatedAtMs,
        CancellationToken cancellationToken = default);

    /// <summary>Returns a setting value, or <see langword="null"/> when it does not exist.</summary>
    Task<string?> GetSettingAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Lists every setting ordered by name.</summary>
    Task<IReadOnlyList<SettingRecord>> ListSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>Deletes a setting; returns <see langword="false"/> when it does not exist.</summary>
    Task<bool> DeleteSettingAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Appends an audit event and returns its assigned id.</summary>
    Task<long> AppendAuditEventAsync(AuditEventRecord record, CancellationToken cancellationToken = default);

    /// <summary>Lists audit events in <c>[fromMs, toMs)</c> order, oldest first.</summary>
    Task<IReadOnlyList<AuditEventRecord>> ListAuditEventsAsync(
        long fromMs,
        long toMs,
        int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists audit events strictly older than the <c>(beforeMs, beforeId)</c> cursor, newest
    /// first. Pass <see cref="long.MaxValue"/> for both to start at the newest row; feed the last
    /// event of a page back in to fetch the next one.
    /// </summary>
    Task<IReadOnlyList<AuditEventRecord>> ListAuditEventsDescendingAsync(
        long beforeMs,
        long beforeId,
        int limit = 100,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes audit events older than <paramref name="beforeMs"/>, keeping the
    /// newest <paramref name="keepAtLeast"/> rows regardless of age, and returns
    /// how many rows went away.
    /// </summary>
    Task<int> TrimAuditEventsAsync(
        long beforeMs,
        int keepAtLeast,
        CancellationToken cancellationToken = default);
}
