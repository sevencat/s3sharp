namespace S3Sharp.Hosting.Console;

/// <summary>An authenticated console principal.</summary>
/// <param name="Name">User name shown in the UI and written to audit events.</param>
/// <param name="Role">What the user may do.</param>
/// <param name="AuthSource">
/// <c>config</c> for the built-in user list, <c>host</c> when an embedder
/// supplied the identity through its own authentication stack.
/// </param>
public sealed record ConsoleUser(string Name, ConsoleRole Role, string AuthSource);

/// <summary>Claim types the embedded-host accessor reads off <c>HttpContext.User</c>.</summary>
public static class ConsoleClaimTypes
{
    public const string Name = "s3sharp:console:name";
    public const string Role = "s3sharp:console:role";
    public const string Source = "s3sharp:console:source";
    public const string SecurityStamp = "s3sharp:console:stamp";
}

/// <summary>Well-known values of the auth-source claim.</summary>
public static class ConsoleAuthSources
{
    public const string Config = "config";
    public const string Host = "host";
}
