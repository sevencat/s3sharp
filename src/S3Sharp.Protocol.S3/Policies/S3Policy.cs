using System.Text.Json;

namespace S3Sharp.Protocol.S3.Policies;

/// <summary>What a single policy statement does when it matches.</summary>
public enum S3PolicyEffect
{
    Allow,
    Deny,
}

/// <summary>
/// An IAM-style policy document limited to what temporary S3 credentials and
/// bucket policies need: <c>Effect</c>, <c>Action</c>/<c>NotAction</c>,
/// <c>Resource</c>/<c>NotResource</c> and <c>Principal</c>, with <c>*</c> and
/// <c>?</c> wildcards. Conditions and the rest of IAM are intentionally not
/// modelled.
/// </summary>
/// <remarks>
/// Evaluation follows IAM: an applicable <c>Deny</c> wins over any <c>Allow</c>,
/// and a request no statement allows is denied. A document that cannot be parsed
/// never allows anything, so a corrupt policy fails closed.
/// </remarks>
public sealed class S3Policy
{
    private const string ResourcePrefix = "arn:aws:s3:::";

    private readonly IReadOnlyList<Statement> _statements;
    private readonly bool _hasConditions;

    private S3Policy(IReadOnlyList<Statement> statements)
    {
        _statements = statements;

        foreach (var statement in statements)
        {
            _hasConditions |= statement.HasCondition;
        }
    }

    /// <summary>
    /// Parses a policy document. Returns <see langword="false"/> when the JSON is
    /// not an object, a statement lacks its required elements, or both halves of
    /// an <c>Action</c>/<c>Resource</c> pair are present at once.
    /// </summary>
    public static bool TryParse(string? json, out S3Policy? policy, out string? error)
    {
        policy = null;
        error = null;

        if (string.IsNullOrWhiteSpace(json))
        {
            error = "The policy document is empty.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "The policy document must be a JSON object.";
                return false;
            }

            var statements = new List<Statement>();
            foreach (var element in ReadStatements(document.RootElement))
            {
                statements.Add(ReadStatement(element));
            }

            policy = new S3Policy(statements);
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
        catch (FormatException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    /// <summary>
    /// Evaluates an <c>(action, bucket, key)</c> triple. A <see langword="null"/>
    /// or empty key addresses the bucket itself, which matches the bucket ARN.
    /// </summary>
    /// <remarks>
    /// This is the identity-policy view: it ignores <c>Principal</c>, because a
    /// permission attached to a key applies to that key's sessions regardless of
    /// who they claim to be.
    /// </remarks>
    public bool IsAllowed(string action, string bucket, string? key)
        => Evaluate(action, bucket, key, static _ => true);

    /// <summary>
    /// Evaluates a request that carries no credentials against a bucket policy.
    /// Only statements whose <c>Principal</c> is absent or names <c>"*"</c> can
    /// match, and a document that contains any <c>Condition</c> is treated as
    /// unreadable for anonymous callers.
    /// </summary>
    /// <remarks>
    /// Conditions cannot be evaluated without the request context, and skipping
    /// them would silently widen a policy such as "allow <c>s3:GetObject</c> from
    /// 10.0.0.0/8" into "allow everyone", so the whole document fails closed
    /// instead.
    /// </remarks>
    public bool IsAllowedForAnonymous(string action, string bucket, string? key)
        => !_hasConditions
            && Evaluate(action, bucket, key, static statement => statement.AppliesToAnonymous);

    private bool Evaluate(string action, string bucket, string? key, Func<Statement, bool> applies)
    {
        ArgumentException.ThrowIfNullOrEmpty(action);
        ArgumentException.ThrowIfNullOrEmpty(bucket);

        var bucketArn = ResourcePrefix + bucket;
        var objectArn = string.IsNullOrEmpty(key) ? null : ResourcePrefix + bucket + "/" + key;

        var allowed = false;
        foreach (var statement in _statements)
        {
            if (!applies(statement) || !statement.Matches(action, bucketArn, objectArn))
            {
                continue;
            }

            if (statement.Effect == S3PolicyEffect.Deny)
            {
                return false;
            }

            allowed = true;
        }

        return allowed;
    }

    private static IEnumerable<JsonElement> ReadStatements(JsonElement root)
    {
        if (!root.TryGetProperty("Statement", out var statement))
        {
            throw new FormatException("The policy document has no Statement element.");
        }

        return statement.ValueKind switch
        {
            JsonValueKind.Object => new[] { statement },
            JsonValueKind.Array => statement.EnumerateArray().ToArray(),
            _ => throw new FormatException("Statement must be an object or an array."),
        };
    }

    private static Statement ReadStatement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Every Statement must be a JSON object.");
        }

        if (!element.TryGetProperty("Effect", out var effectElement)
            || effectElement.ValueKind != JsonValueKind.String)
        {
            throw new FormatException("Every Statement must have an Effect.");
        }

        var effect = effectElement.GetString() switch
        {
            var value when string.Equals(value, "Allow", StringComparison.OrdinalIgnoreCase) => S3PolicyEffect.Allow,
            var value when string.Equals(value, "Deny", StringComparison.OrdinalIgnoreCase) => S3PolicyEffect.Deny,
            _ => throw new FormatException("Effect must be Allow or Deny."),
        };

        var actions = ReadNameList(element, "Action");
        var notActions = ReadNameList(element, "NotAction");
        if ((actions is null) == (notActions is null))
        {
            throw new FormatException("A Statement must have exactly one of Action or NotAction.");
        }

        var resources = ReadNameList(element, "Resource");
        var notResources = ReadNameList(element, "NotResource");
        if ((resources is null) == (notResources is null))
        {
            throw new FormatException("A Statement must have exactly one of Resource or NotResource.");
        }

        return new Statement(
            effect,
            actions ?? Array.Empty<string>(),
            notActions ?? Array.Empty<string>(),
            resources ?? Array.Empty<string>(),
            notResources ?? Array.Empty<string>(),
            appliesToAnonymous: ReadPrincipal(element) ?? false,
            hasCondition: element.TryGetProperty("Condition", out _));
    }

    /// <summary>
    /// Reads the <c>Principal</c> of a statement. An absent principal matches an
    /// anonymous caller not at all: a bucket policy that does not say
    /// <c>"*"</c> was never meant to be public, and S3 itself rejects a bucket
    /// policy without one.
    /// </summary>
    private static bool? ReadPrincipal(JsonElement element)
        => element.TryGetProperty("Principal", out var value) ? NamesEveryone(value) : null;

    private static bool NamesEveryone(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString() == "*";

            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    if (NamesEveryone(item))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Object:
                // "Principal": { "AWS": "*" } and its service/federated variants.
                foreach (var property in value.EnumerateObject())
                {
                    if (NamesEveryone(property.Value))
                    {
                        return true;
                    }
                }

                return false;

            default:
                throw new FormatException(
                    "Principal must be \"*\", a string, an array of strings, or an object of those.");
        }
    }

    /// <summary>Reads a string or a string array; <see langword="null"/> when absent.</summary>
    private static string[]? ReadNameList(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return new[] { value.GetString()! };
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException($"{name} must be a string or an array of strings.");
        }

        var names = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new FormatException($"{name} must contain only strings.");
            }

            names.Add(item.GetString()!);
        }

        return names.ToArray();
    }

    private sealed class Statement
    {
        private readonly string[] _actions;
        private readonly string[] _notActions;
        private readonly string[] _resources;
        private readonly string[] _notResources;

        public Statement(
            S3PolicyEffect effect,
            string[] actions,
            string[] notActions,
            string[] resources,
            string[] notResources,
            bool appliesToAnonymous,
            bool hasCondition)
        {
            Effect = effect;
            _actions = actions;
            _notActions = notActions;
            _resources = resources;
            _notResources = notResources;
            AppliesToAnonymous = appliesToAnonymous;
            HasCondition = hasCondition;
        }

        public S3PolicyEffect Effect { get; }

        /// <summary>True when the statement's <c>Principal</c> admits anonymous callers.</summary>
        public bool AppliesToAnonymous { get; }

        /// <summary>True when the statement carries a <c>Condition</c> this engine cannot evaluate.</summary>
        public bool HasCondition { get; }

        public bool Matches(string action, string bucketArn, string? objectArn)
            => MatchesAction(action) && MatchesResource(bucketArn, objectArn);

        private bool MatchesAction(string action)
        {
            if (_actions.Length > 0)
            {
                return AnyMatch(_actions, action, ignoreCase: true);
            }

            return !AnyMatch(_notActions, action, ignoreCase: true);
        }

        private bool MatchesResource(string bucketArn, string? objectArn)
        {
            // The resource of an object request is the object ARN, so a policy
            // that only names the bucket does not cover its keys, exactly as in
            // IAM where object access needs "bucket/*".
            var target = objectArn ?? bucketArn;

            if (_resources.Length > 0)
            {
                return AnyMatch(_resources, target, ignoreCase: false);
            }

            return !AnyMatch(_notResources, target, ignoreCase: false);
        }

        private static bool AnyMatch(string[] patterns, string value, bool ignoreCase)
        {
            foreach (var pattern in patterns)
            {
                if (IsWildcardMatch(pattern, value, ignoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Matches <c>*</c> (any run, including <c>/</c>) and <c>?</c> (one
    /// character) by backtracking to the last star, which also handles patterns
    /// such as <c>a*b*c</c> in one pass.
    /// </summary>
    private static bool IsWildcardMatch(string pattern, string value, bool ignoreCase)
    {
        var patternIndex = 0;
        var valueIndex = 0;
        var starIndex = -1;
        var resumeIndex = 0;

        while (valueIndex < value.Length)
        {
            if (patternIndex < pattern.Length
                && (pattern[patternIndex] == '?' || CharsEqual(pattern[patternIndex], value[valueIndex], ignoreCase)))
            {
                patternIndex++;
                valueIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                resumeIndex = valueIndex;
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                valueIndex = ++resumeIndex;
            }
            else
            {
                return false;
            }
        }

        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
        {
            patternIndex++;
        }

        return patternIndex == pattern.Length;
    }

    private static bool CharsEqual(char left, char right, bool ignoreCase)
        => ignoreCase
            ? char.ToLowerInvariant(left) == char.ToLowerInvariant(right)
            : left == right;
}
