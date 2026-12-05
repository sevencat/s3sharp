using System.Security.Cryptography;

namespace S3Sharp.Protocol.S3.Sts;

/// <summary>
/// Mints the temporary credentials an <c>AssumeRole</c> response carries. The
/// access key id keeps the AWS <c>ASIA</c> prefix so clients and operators can
/// tell a session credential from a static one at a glance.
/// </summary>
public static class StsCredentialFactory
{
    /// <summary>Prefix AWS uses for temporary access key ids.</summary>
    public const string AccessKeyPrefix = "ASIA";

    /// <summary>Total length of a temporary access key id, prefix included.</summary>
    public const int AccessKeyIdLength = 20;

    /// <summary>Length of a secret access key: a 30-byte value in base64.</summary>
    public const int SecretAccessKeyLength = 40;

    private const int AccessKeySuffixLength = AccessKeyIdLength - 4;
    private const int SecretAccessKeyBytes = 30;
    private const int SessionTokenBytes = 64;
    private const string AccessKeyAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    /// <summary>
    /// Creates a credential set that is already usable but not yet persisted;
    /// the caller writes it to <c>sts_session</c> before returning it.
    /// </summary>
    public static StsCredentials Create(DateTimeOffset now, int durationSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(durationSeconds);

        return new StsCredentials(
            CreateAccessKeyId(),
            CreateSecretAccessKey(),
            CreateSessionToken(),
            now.AddSeconds(durationSeconds));
    }

    public static string CreateAccessKeyId()
    {
        Span<char> suffix = stackalloc char[AccessKeySuffixLength];
        for (var i = 0; i < suffix.Length; i++)
        {
            suffix[i] = AccessKeyAlphabet[RandomNumberGenerator.GetInt32(AccessKeyAlphabet.Length)];
        }

        return AccessKeyPrefix + new string(suffix);
    }

    public static string CreateSecretAccessKey()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(SecretAccessKeyBytes));

    /// <summary>An opaque, URL-safe token; clients may pass it in a query string.</summary>
    public static string CreateSessionToken()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(SessionTokenBytes))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}
