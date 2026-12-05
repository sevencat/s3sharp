using System.Security.Cryptography;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting.Console;

/// <summary>
/// Default <see cref="ICredentialStore"/>: access keys live in the metadata
/// database, exactly where the data plane reads them from.
/// </summary>
public sealed class MetadataCredentialStore : ICredentialStore
{
    // AWS access key ids are 20 characters and start with AKIA; secrets are 40
    // characters of the base64 alphabet.
    private const string IdPrefix = "AKIA";
    private const string IdAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string SecretAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

    private readonly IMetadataStore _store;
    private readonly TimeProvider _time;

    public MetadataCredentialStore(IMetadataStore store, TimeProvider time)
    {
        _store = store;
        _time = time;
    }

    public Task<IReadOnlyList<AccessKeyRecord>> ListAccessKeysAsync(
        CancellationToken cancellationToken = default) => _store.ListAccessKeysAsync(cancellationToken);

    public Task<AccessKeyRecord?> FindAccessKeyAsync(
        string accessKeyId,
        CancellationToken cancellationToken = default) => _store.FindAccessKeyAsync(accessKeyId, cancellationToken);

    public async Task<AccessKeyRecord> CreateAccessKeyAsync(
        string? description,
        long? expiresAtMs,
        CancellationToken cancellationToken = default)
    {
        var record = new AccessKeyRecord(
            IdPrefix + RandomString(IdAlphabet, 16),
            RandomString(SecretAlphabet, 40),
            AccessKeyStatus.Enabled,
            IsRoot: false,
            string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            _time.GetUtcNow().ToUnixTimeMilliseconds(),
            expiresAtMs);

        await _store.PutAccessKeyAsync(record, cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<AccessKeyRecord?> RotateAccessKeyAsync(
        string accessKeyId,
        CancellationToken cancellationToken = default)
    {
        var existing = await _store.FindAccessKeyAsync(accessKeyId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return null;
        }

        var rotated = existing with { SecretAccessKey = RandomString(SecretAlphabet, 40) };
        await _store.PutAccessKeyAsync(rotated, cancellationToken).ConfigureAwait(false);
        return rotated;
    }

    public async Task DeleteAccessKeyAsync(
        string accessKeyId,
        CancellationToken cancellationToken = default) =>
        await _store.DeleteAccessKeyAsync(accessKeyId, cancellationToken).ConfigureAwait(false);

    private static string RandomString(string alphabet, int length)
    {
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return new string(chars);
    }
}
