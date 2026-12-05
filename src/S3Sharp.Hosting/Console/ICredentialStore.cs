using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting.Console;

/// <summary>
/// The console's window onto S3 credentials. It hides where keys live so an
/// embedder can replace the store with its own IAM without changing endpoints.
/// </summary>
public interface ICredentialStore
{
    /// <summary>Lists every key, including secrets; callers must not echo secrets.</summary>
    Task<IReadOnlyList<AccessKeyRecord>> ListAccessKeysAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns one key, or <see langword="null"/> when it does not exist.</summary>
    Task<AccessKeyRecord?> FindAccessKeyAsync(
        string accessKeyId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a non-root key and returns it including the freshly generated secret.</summary>
    Task<AccessKeyRecord> CreateAccessKeyAsync(
        string? description,
        long? expiresAtMs,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the secret of an existing key, keeping its id, description,
    /// status and expiry, and returns the key with the new secret. Returns
    /// <see langword="null"/> when the key does not exist.
    /// </summary>
    Task<AccessKeyRecord?> RotateAccessKeyAsync(
        string accessKeyId,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a key. Deleting a missing key is not an error.</summary>
    Task DeleteAccessKeyAsync(string accessKeyId, CancellationToken cancellationToken = default);
}
