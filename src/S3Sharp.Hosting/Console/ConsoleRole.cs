namespace S3Sharp.Hosting.Console;

/// <summary>
/// What a console user may do. <see cref="Auditor"/> and <see cref="Operator"/>
/// are orthogonal capabilities; only <see cref="Admin"/> holds both.
/// </summary>
public enum ConsoleRole
{
    ReadOnly = 0,
    Auditor = 1,
    Operator = 2,
    Admin = 3,
}

public static class ConsoleRoleExtensions
{
    /// <summary>
    /// True when a user holding <paramref name="actual"/> satisfies
    /// <paramref name="required"/>. An auditor may read the audit trail but not
    /// mutate buckets; an operator may mutate buckets but not read the audit
    /// trail; an admin satisfies every check.
    /// </summary>
    public static bool Allows(this ConsoleRole actual, ConsoleRole required) => required switch
    {
        ConsoleRole.ReadOnly => true,
        ConsoleRole.Auditor => actual is ConsoleRole.Auditor or ConsoleRole.Admin,
        ConsoleRole.Operator => actual is ConsoleRole.Operator or ConsoleRole.Admin,
        ConsoleRole.Admin => actual is ConsoleRole.Admin,
        _ => false,
    };
}
