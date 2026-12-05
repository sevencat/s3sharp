using System.Security.Cryptography;
using System.Text;

namespace S3Sharp.Hosting.Console;

/// <summary>
/// Double-submit CSRF token: a random value in a script-readable cookie that
/// every unsafe console request must mirror in <see cref="ConsoleAuthenticationDefaults.CsrfHeaderName"/>.
/// </summary>
internal static class ConsoleCsrf
{
    private const int TokenBytes = 32;

    public static string NewToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(TokenBytes)).ToLowerInvariant();

    public static string? ReadCookie(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Request.Cookies.TryGetValue(ConsoleAuthenticationDefaults.CsrfCookieName, out var token)
            && !string.IsNullOrEmpty(token)
            ? token
            : null;
    }

    /// <summary>
    /// Returns the token already in the request cookie, or issues a fresh one.
    /// GET <c>/session</c> and a successful login both call this.
    /// </summary>
    public static string EnsureCookie(HttpContext context, S3SharpOptions options)
    {
        var existing = ReadCookie(context);
        if (existing is not null)
        {
            return existing;
        }

        var token = NewToken();
        WriteCookie(context, options, token);
        return token;
    }

    public static void WriteCookie(HttpContext context, S3SharpOptions options, string token)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);

        context.Response.Cookies.Append(
            ConsoleAuthenticationDefaults.CsrfCookieName,
            token,
            CsrfCookieOptions(context, options));
    }

    /// <summary>
    /// True when the header and the cookie are both present and equal under a
    /// fixed-time comparison.
    /// </summary>
    public static bool Validate(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var header = context.Request.Headers[ConsoleAuthenticationDefaults.CsrfHeaderName].ToString();
        var cookie = ReadCookie(context);
        if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(cookie))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(header),
            Encoding.UTF8.GetBytes(cookie));
    }

    public static void DeleteCookie(HttpContext context, S3SharpOptions options)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);

        context.Response.Cookies.Delete(
            ConsoleAuthenticationDefaults.CsrfCookieName,
            CsrfCookieOptions(context, options));
    }

    // The console document lives under AdminPath, a sibling of ConsolePath, so
    // the token cookie has to span the whole site: the SPA can only read it from
    // AdminPath, and the API can only validate it if the browser also sends it
    // to ConsolePath. The value is a per-session nonce with no identity in it.
    private static CookieOptions CsrfCookieOptions(HttpContext context, S3SharpOptions options) => new()
    {
        HttpOnly = false,
        SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
        Secure = context.Request.IsHttps,
        Path = "/",
        MaxAge = ConsoleAuthenticationDefaults.SessionLifetime(options.ConsoleSessionHours),
    };
}
