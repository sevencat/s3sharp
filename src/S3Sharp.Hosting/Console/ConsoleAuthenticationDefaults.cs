namespace S3Sharp.Hosting.Console;

/// <summary>
/// Names the console authentication scheme, its cookies, and the header that
/// carries the CSRF token. The same values are part of the browser contract, so
/// they are public rather than incidental.
/// </summary>
public static class ConsoleAuthenticationDefaults
{
    /// <summary>Scheme used for the standalone console cookie.</summary>
    public const string AuthenticationScheme = "s3sharp-console";

    /// <summary>Session cookie. HttpOnly, so scripts cannot read it.</summary>
    public const string CookieName = "s3sharp-console";

    /// <summary>Double-submit CSRF cookie. Readable by the console UI.</summary>
    public const string CsrfCookieName = "s3sharp-console-csrf";

    /// <summary>Header the client must mirror from <see cref="CsrfCookieName"/>.</summary>
    public const string CsrfHeaderName = "X-S3Sharp-CSRF";

    /// <summary>Absolute session lifetime, clamped to the documented 1..24 hours.</summary>
    public static TimeSpan SessionLifetime(int hours) => TimeSpan.FromHours(Math.Clamp(hours, 1, 24));

    /// <summary>
    /// True when the console authenticates its own users and therefore needs a
    /// cookie scheme. Embedded hosts that own identity leave
    /// <see cref="S3SharpOptions.ConsoleUsers"/> empty and keep their own stack.
    /// </summary>
    public static bool RequiresCookieSession(S3SharpOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        return options.ConsoleUsers.Count > 0;
    }

    /// <summary>
    /// Normalizes the console mount point for cookie paths: absolute, no
    /// trailing slash. Rejects anything that would silently spread the cookies
    /// over the whole site.
    /// </summary>
    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path[0] != '/')
        {
            throw new InvalidOperationException(
                $"{nameof(S3SharpOptions.ConsolePath)} must be an absolute path beginning with '/'.");
        }

        return path.Length > 1 && path.EndsWith('/') ? path.TrimEnd('/') : path;
    }
}
