namespace S3Sharp.Protocol.S3.Policies;

/// <summary>
/// Combines a session policy with the policy of the access key that issued the
/// session. The effective permission is the intersection: an action must be
/// allowed by both policies, which is how a key's own scope constrains every
/// session it hands out.
/// </summary>
/// <remarks>
/// A missing policy means that level is unrestricted. A policy that does not
/// parse denies everything, so a corrupt document fails closed rather than
/// silently granting access.
/// </remarks>
public static class S3PolicyEvaluator
{
    /// <summary>
    /// Decides one request. <paramref name="parentPolicyJson"/> is the policy of
    /// the access key that signed the STS call; pass <see langword="null"/> when
    /// that key is unrestricted.
    /// </summary>
    public static bool IsAllowed(
        string action,
        string bucket,
        string? key,
        string? sessionPolicyJson,
        string? parentPolicyJson)
    {
        ArgumentException.ThrowIfNullOrEmpty(action);
        ArgumentException.ThrowIfNullOrEmpty(bucket);

        return Allows(sessionPolicyJson, action, bucket, key)
            && Allows(parentPolicyJson, action, bucket, key);
    }

    private static bool Allows(string? policyJson, string action, string bucket, string? key)
        => policyJson is null
            || (S3Policy.TryParse(policyJson, out var policy, out _) && policy!.IsAllowed(action, bucket, key));
}
