namespace S3Sharp.Hosting.Console;

/// <summary>
/// Everything one console request handler needs: the caller resolved once, the
/// credential window, the cancellation token, and the role guard that writes the
/// 401/403 on the caller's behalf so no handler forgets it.
/// </summary>
internal sealed class ConsoleScope
{
    private readonly HttpContext _context;

    public ConsoleScope(HttpContext context, ConsoleUser? user, string requestId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(requestId);

        _context = context;
        User = user;
        RequestId = requestId;
    }

    public HttpContext Context => _context;

    /// <summary>The caller, or <see langword="null"/> when the request is anonymous.</summary>
    public ConsoleUser? User { get; }

    public string RequestId { get; }

    public CancellationToken CancellationToken => _context.RequestAborted;

    /// <summary>
    /// Resolved on first use rather than in the constructor: a host without a
    /// metadata store still serves anonymous routes such as <c>ping</c>.
    /// </summary>
    public ICredentialStore Credentials => _context.RequestServices.GetRequiredService<ICredentialStore>();

    /// <summary>
    /// Returns the scope when the caller holds <paramref name="required"/>;
    /// otherwise writes 401 (anonymous) or 403 (too weak) and returns
    /// <see langword="null"/>.
    /// </summary>
    public async Task<ConsoleScope?> RequireRoleAsync(ConsoleRole required)
    {
        if (User is null)
        {
            await ConsoleJson.WriteErrorAsync(
                _context,
                new ConsoleApiError(ConsoleErrorCodes.Unauthorized, "Sign in to use the console API."));
            return null;
        }

        if (!User.Role.Allows(required))
        {
            await ConsoleJson.WriteErrorAsync(
                _context,
                new ConsoleApiError(
                    ConsoleErrorCodes.Forbidden,
                    $"The {User.Role} role cannot perform this action."));
            return null;
        }

        return this;
    }
}
