namespace S3Sharp.Hosting.Console;

/// <summary>
/// Resolves the console principal for a request. Standalone mode installs a
/// cookie-backed implementation; embedded mode leaves the host's own
/// authentication in charge and reads the result off <c>HttpContext.User</c>.
/// </summary>
public interface IConsoleUserAccessor
{
    /// <summary>Returns the caller, or <see langword="null"/> when the request is anonymous.</summary>
    ValueTask<ConsoleUser?> ResolveAsync(
        HttpContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Embedded-mode default: trusts claims the host has already authenticated.
/// </summary>
public sealed class ClaimsConsoleUserAccessor : IConsoleUserAccessor
{
    public ValueTask<ConsoleUser?> ResolveAsync(
        HttpContext context,
        CancellationToken cancellationToken = default)
    {
        var name = context.User.FindFirst(ConsoleClaimTypes.Name)?.Value;
        var roleValue = context.User.FindFirst(ConsoleClaimTypes.Role)?.Value;

        if (string.IsNullOrEmpty(name)
            || !Enum.TryParse(roleValue, ignoreCase: true, out ConsoleRole role))
        {
            return ValueTask.FromResult<ConsoleUser?>(null);
        }

        var source = context.User.FindFirst(ConsoleClaimTypes.Source)?.Value;
        return ValueTask.FromResult<ConsoleUser?>(
            new ConsoleUser(name, role, string.IsNullOrEmpty(source) ? ConsoleAuthSources.Host : source));
    }
}

/// <summary>Default before any authentication mode is configured: never authorizes.</summary>
public sealed class AnonymousConsoleUserAccessor : IConsoleUserAccessor
{
    public ValueTask<ConsoleUser?> ResolveAsync(
        HttpContext context,
        CancellationToken cancellationToken = default) => ValueTask.FromResult<ConsoleUser?>(null);
}
