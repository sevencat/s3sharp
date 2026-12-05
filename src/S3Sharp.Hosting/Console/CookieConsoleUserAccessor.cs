namespace S3Sharp.Hosting.Console;

/// <summary>
/// Standalone-mode accessor: reads the principal the cookie handler built and
/// re-checks it against the configured user list on every request. A cookie
/// whose security stamp no longer matches — because the password changed or the
/// account was removed — resolves to <see langword="null"/> and the console
/// answers 401.
/// </summary>
internal sealed class CookieConsoleUserAccessor : IConsoleUserAccessor
{
    private readonly ConsoleUserDirectory _directory;

    public CookieConsoleUserAccessor(ConsoleUserDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        _directory = directory;
    }

    public ValueTask<ConsoleUser?> ResolveAsync(
        HttpContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var principal = context.User;
        if (principal.Identity?.IsAuthenticated != true)
        {
            return ValueTask.FromResult<ConsoleUser?>(null);
        }

        var name = principal.FindFirst(ConsoleClaimTypes.Name)?.Value;
        var stamp = principal.FindFirst(ConsoleClaimTypes.SecurityStamp)?.Value;
        var roleValue = principal.FindFirst(ConsoleClaimTypes.Role)?.Value;

        if (string.IsNullOrEmpty(name)
            || string.IsNullOrEmpty(roleValue)
            || !_directory.MatchesStamp(name, stamp)
            || !Enum.TryParse(roleValue, ignoreCase: true, out ConsoleRole role)
            || !Enum.IsDefined(role))
        {
            return ValueTask.FromResult<ConsoleUser?>(null);
        }

        return ValueTask.FromResult<ConsoleUser?>(new ConsoleUser(name, role, ConsoleAuthSources.Config));
    }
}
