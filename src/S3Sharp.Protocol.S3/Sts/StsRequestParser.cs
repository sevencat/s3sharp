using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace S3Sharp.Protocol.S3.Sts;

/// <summary>
/// Parses and validates the STS Query protocol (the same parameter set arrives
/// in the query string or in an <c>application/x-www-form-urlencoded</c> body).
/// It is transport-agnostic on purpose: the HTTP layer only has to flatten
/// query plus form into a case-insensitive dictionary.
/// </summary>
public static partial class StsRequestParser
{
    /// <summary>Parameter names the Query API uses; lookups are case-insensitive.</summary>
    public static bool TryParse(
        IReadOnlyDictionary<string, string?> parameters,
        out StsRequest? request,
        out StsError? error)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        request = null;
        error = null;

        var actionText = Get(parameters, "Action");
        if (string.IsNullOrEmpty(actionText))
        {
            error = new StsError(StsErrorCodes.MissingAction, "The request must contain the parameter Action.");
            return false;
        }

        if (!TryParseAction(actionText, out var action))
        {
            error = new StsError(
                StsErrorCodes.InvalidAction,
                $"The action '{actionText}' is not valid for this endpoint.");
            return false;
        }

        if (!TryParseDuration(parameters, action, out var durationSeconds, out error))
        {
            return false;
        }

        var roleArn = Get(parameters, "RoleArn");
        var serialNumber = Get(parameters, "SerialNumber");
        var tokenCode = Get(parameters, "TokenCode");
        var roleSessionName = Get(parameters, "RoleSessionName");
        string? policy = null;

        if (action == StsAction.AssumeRole)
        {
            if (!TryValidateRoleSessionName(roleSessionName, out error))
            {
                return false;
            }

            policy = Get(parameters, "Policy");
            if (!TryValidatePolicy(policy, out error))
            {
                return false;
            }
        }
        else
        {
            // GetSessionToken has no session name; keep the record shape uniform.
            roleSessionName = null;
        }

        request = new StsRequest(
            action,
            roleArn,
            roleSessionName ?? string.Empty,
            durationSeconds,
            policy,
            serialNumber,
            tokenCode);
        return true;
    }

    /// <summary>Fills a mutable dictionary from a query/form collection the caller already flattened.</summary>
    public static Dictionary<string, string?> ToParameterMap(
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in values)
        {
            foreach (var value in pair.Value)
            {
                // First non-empty value wins; duplicate keys are not meaningful here.
                if (!map.ContainsKey(pair.Key))
                {
                    map[pair.Key] = value;
                }
            }
        }

        return map;
    }

    private static bool TryParseAction(string value, out StsAction action)
    {
        if (value.Equals(nameof(StsAction.AssumeRole), StringComparison.OrdinalIgnoreCase))
        {
            action = StsAction.AssumeRole;
            return true;
        }

        if (value.Equals(nameof(StsAction.GetSessionToken), StringComparison.OrdinalIgnoreCase))
        {
            action = StsAction.GetSessionToken;
            return true;
        }

        if (value.Equals(nameof(StsAction.GetCallerIdentity), StringComparison.OrdinalIgnoreCase))
        {
            action = StsAction.GetCallerIdentity;
            return true;
        }

        action = default;
        return false;
    }

    private static bool TryParseDuration(
        IReadOnlyDictionary<string, string?> parameters,
        StsAction action,
        out int durationSeconds,
        out StsError? error)
    {
        durationSeconds = StsLimits.DefaultDurationSeconds;
        error = null;

        // GetCallerIdentity mints nothing, so it has no session to bound; any
        // DurationSeconds a client sends is irrelevant and is not validated.
        if (action == StsAction.GetCallerIdentity)
        {
            durationSeconds = 0;
            return true;
        }

        var text = Get(parameters, "DurationSeconds");
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
        {
            error = new StsError(
                StsErrorCodes.ValidationError,
                "DurationSeconds must be an integer number of seconds.");
            return false;
        }

        var (min, max) = action == StsAction.AssumeRole
            ? (StsLimits.AssumeRoleMinDurationSeconds, StsLimits.AssumeRoleMaxDurationSeconds)
            : (StsLimits.GetSessionTokenMinDurationSeconds, StsLimits.GetSessionTokenMaxDurationSeconds);

        if (value < min || value > max)
        {
            error = new StsError(
                StsErrorCodes.ValidationError,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"DurationSeconds must be between {min} and {max} for {action}."));
            return false;
        }

        durationSeconds = value;
        return true;
    }

    private static bool TryValidateRoleSessionName(string? value, out StsError? error)
    {
        error = null;

        if (string.IsNullOrEmpty(value))
        {
            error = new StsError(
                StsErrorCodes.ValidationError,
                "RoleSessionName is required for AssumeRole.");
            return false;
        }

        if (value.Length < StsLimits.MinRoleSessionNameLength
            || value.Length > StsLimits.MaxRoleSessionNameLength
            || !RoleSessionNamePattern().IsMatch(value))
        {
            error = new StsError(
                StsErrorCodes.ValidationError,
                "RoleSessionName must be 2-64 characters from [A-Za-z0-9+=,.@_-].");
            return false;
        }

        return true;
    }

    private static bool TryValidatePolicy(string? policy, out StsError? error)
    {
        error = null;

        if (string.IsNullOrEmpty(policy))
        {
            return true;
        }

        if (policy.Length > StsLimits.MaxPolicyLength)
        {
            error = new StsError(
                StsErrorCodes.ValidationError,
                $"Policy must not exceed {StsLimits.MaxPolicyLength.ToString(CultureInfo.InvariantCulture)} characters.");
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(policy);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = new StsError(
                    StsErrorCodes.MalformedPolicyDocument,
                    "Policy must be a JSON object.");
                return false;
            }
        }
        catch (JsonException)
        {
            error = new StsError(
                StsErrorCodes.MalformedPolicyDocument,
                "Policy is not valid JSON.");
            return false;
        }

        return true;
    }

    private static string? Get(IReadOnlyDictionary<string, string?> parameters, string name)
        => parameters.TryGetValue(name, out var value) ? value : null;

    [GeneratedRegex("^[A-Za-z0-9+=,.@_\\-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RoleSessionNamePattern();
}
