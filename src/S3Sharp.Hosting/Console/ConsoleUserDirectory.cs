using System.Security.Cryptography;
using System.Text;

namespace S3Sharp.Hosting.Console;

/// <summary>
/// A snapshot of <see cref="S3SharpOptions.ConsoleUsers"/> taken the first time
/// the directory is resolved. Password hashes and security stamps are computed
/// once, because both are compared on every request and neither can change
/// while the process runs.
/// </summary>
internal sealed class ConsoleUserDirectory
{
    private readonly Dictionary<string, ConsoleAccount> _accounts;

    public ConsoleUserDirectory(IOptions<S3SharpOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Ordinal: user names are documented as case-sensitive, so "Admin" and
        // "admin" are different accounts rather than one.
        _accounts = new Dictionary<string, ConsoleAccount>(StringComparer.Ordinal);
        foreach (var user in options.Value.ConsoleUsers)
        {
            if (string.IsNullOrWhiteSpace(user.Name))
            {
                continue;
            }

            // A later duplicate replaces an earlier one; the last entry wins the
            // same way configuration providers do.
            _accounts[user.Name] = new ConsoleAccount(
                user,
                StampOf(user.Name, user.Password),
                SHA256.HashData(Encoding.UTF8.GetBytes(user.Password)));
        }
    }

    public bool IsEmpty => _accounts.Count == 0;

    public ConsoleUserOptions? Find(string? name) =>
        name is not null && _accounts.TryGetValue(name, out var account) ? account.Options : null;

    /// <summary>The current stamp of an account, or <see langword="null"/> when it is gone.</summary>
    public string? StampOf(string? name) =>
        name is not null && _accounts.TryGetValue(name, out var account) ? account.Stamp : null;

    /// <summary>
    /// Compares SHA-256 digests rather than the raw passwords, so the comparison
    /// takes the same time whatever the inputs look like.
    /// </summary>
    public bool VerifyPassword(string? name, string password)
    {
        if (name is null || !_accounts.TryGetValue(name, out var account))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            account.PasswordHash,
            SHA256.HashData(Encoding.UTF8.GetBytes(password)));
    }

    /// <summary>
    /// True when <paramref name="stamp"/> is the security stamp of the account
    /// that still exists under <paramref name="name"/>. Removing the account or
    /// changing its configured password invalidates every cookie issued so far.
    /// </summary>
    public bool MatchesStamp(string? name, string? stamp)
    {
        if (string.IsNullOrEmpty(stamp) || name is null || !_accounts.TryGetValue(name, out var account))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            account.StampBytes,
            Encoding.ASCII.GetBytes(stamp.ToLowerInvariant()));
    }

    /// <summary>
    /// Lower-case hex SHA-256 of <c>name + "\n" + password</c>. The newline
    /// keeps the pair unambiguous, so ("ab", "c") and ("a", "bc") differ.
    /// </summary>
    internal static string StampOf(string name, string password)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(name + "\n" + password));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private sealed record ConsoleAccount(ConsoleUserOptions Options, string Stamp, byte[] PasswordHash)
    {
        public byte[] StampBytes { get; } = Encoding.ASCII.GetBytes(Stamp);
    }
}
