namespace S3Sharp.Hosting.Console;

/// <summary>
/// One console account configured on <see cref="S3SharpOptions.ConsoleUsers"/>.
/// Standalone mode authenticates against this list; embedders that own their
/// identity stack leave it empty.
/// </summary>
public sealed class ConsoleUserOptions
{
    /// <summary>User name, matched case-sensitively.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Password in configuration. It never leaves the process.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>What the account may do.</summary>
    public ConsoleRole Role { get; set; } = ConsoleRole.ReadOnly;
}
