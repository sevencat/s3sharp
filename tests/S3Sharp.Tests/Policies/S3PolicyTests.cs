using S3Sharp.Protocol.S3.Policies;
using Xunit;

namespace S3Sharp.Tests.Policies;

/// <summary>
/// The policy engine is what keeps a temporary credential inside its prefix, so
/// these cases pin the IAM rules the evaluator depends on: wildcard shapes,
/// explicit deny precedence, bucket-level ARNs, and failing closed on bad JSON.
/// </summary>
public sealed class S3PolicyTests
{
    [Theory]
    [InlineData("s3:GetObject", "photos", "2024/a.jpg", true)]
    [InlineData("s3:GetObject", "photos", "2023/a.jpg", false)]
    [InlineData("s3:PutObject", "photos", "2024/a.jpg", false)]
    [InlineData("s3:GetObject", "videos", "2024/a.jpg", false)]
    [InlineData("s3:GetObject", "photos", "2024/nested/deep.jpg", true)]
    public void PrefixPolicyAllowsOnlyItsPrefix(
        string action,
        string bucket,
        string key,
        bool expected)
    {
        var policy = Allow("s3:GetObject", "arn:aws:s3:::photos/2024/*");

        Assert.Equal(expected, Parse(policy).IsAllowed(action, bucket, key));
    }

    [Fact]
    public void ExplicitDenyOverridesAnyAllow()
    {
        var policy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                { "Effect": "Allow", "Action": "s3:*", "Resource": "arn:aws:s3:::photos/*" },
                { "Effect": "Deny", "Action": "s3:DeleteObject", "Resource": "arn:aws:s3:::photos/*" }
              ]
            }
            """;

        var parsed = Parse(policy);

        Assert.True(parsed.IsAllowed("s3:GetObject", "photos", "a.jpg"));
        Assert.False(parsed.IsAllowed("s3:DeleteObject", "photos", "a.jpg"));
    }

    [Fact]
    public void NotActionAndNotResourceInvertTheMatch()
    {
        var policy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "NotAction": "s3:DeleteObject",
                  "NotResource": "arn:aws:s3:::private/*"
                }
              ]
            }
            """;

        var parsed = Parse(policy);

        Assert.True(parsed.IsAllowed("s3:GetObject", "photos", "a.jpg"));
        Assert.False(parsed.IsAllowed("s3:DeleteObject", "photos", "a.jpg"));
        Assert.False(parsed.IsAllowed("s3:GetObject", "private", "a.jpg"));
    }

    [Fact]
    public void BucketLevelArnMatchesRequestsWithoutAKey()
    {
        var parsed = Parse(Allow("s3:ListBucket", "arn:aws:s3:::photos"));

        Assert.True(parsed.IsAllowed("s3:ListBucket", "photos", key: null));
        Assert.True(parsed.IsAllowed("s3:ListBucket", "photos", key: string.Empty));
        Assert.False(parsed.IsAllowed("s3:ListBucket", "photos", "a.jpg"));
    }

    [Fact]
    public void WildcardsSpanSlashes()
    {
        var parsed = Parse(Allow("s3:Get*", "arn:aws:s3:::photos/*/thumb.jpg"));

        Assert.True(parsed.IsAllowed("s3:GetObject", "photos", "a/b/thumb.jpg"));
        Assert.False(parsed.IsAllowed("s3:GetObject", "photos", "a/b/full.jpg"));
    }

    [Fact]
    public void ActionNamesAreCaseInsensitiveButResourcesAreNot()
    {
        var parsed = Parse(Allow("S3:getobject", "arn:aws:s3:::photos/*"));

        Assert.True(parsed.IsAllowed("s3:GetObject", "photos", "a.jpg"));
        Assert.False(parsed.IsAllowed("s3:GetObject", "Photos", "a.jpg"));
    }

    [Fact]
    public void AStatementObjectIsAcceptedWithoutAnArray()
    {
        var policy = """
            {
              "Statement": {
                "Effect": "Allow",
                "Action": "s3:ListBucket",
                "Resource": "arn:aws:s3:::photos"
              }
            }
            """;

        Assert.True(Parse(policy).IsAllowed("s3:ListBucket", "photos", key: null));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"Statement":42}""")]
    [InlineData("""{"Statement":[{"Effect":"Allow"}]}""")]
    [InlineData("""{"Statement":[{"Effect":"Allow","Action":"s3:GetObject"}]}""")]
    [InlineData("""{"Statement":[{"Effect":"Permit","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"}]}""")]
    [InlineData("""{"Statement":[{"Effect":"Allow","Action":"a","NotAction":"b","Resource":"c"}]}""")]
    [InlineData("""{"Statement":[{"Effect":"Allow","Action":"a","Resource":"c","NotResource":"d"}]}""")]
    [InlineData("""{"Statement":[{"Effect":"Allow","Action":7,"Resource":"c"}]}""")]
    public void MalformedDocumentsAreRejected(string json)
    {
        Assert.False(S3Policy.TryParse(json, out var policy, out var error));
        Assert.Null(policy);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void AnonymousEvaluationNeedsAnEveryonePrincipal()
    {
        var publicRead = """
            {"Statement":[{"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"}]}
            """;
        var namedPrincipal = """
            {"Statement":[{"Effect":"Allow","Principal":{"AWS":"arn:aws:iam::111122223333:user/a"},"Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"}]}
            """;

        Assert.True(Parse(publicRead).IsAllowedForAnonymous("s3:GetObject", "photos", "a.jpg"));
        Assert.False(Parse(namedPrincipal).IsAllowedForAnonymous("s3:GetObject", "photos", "a.jpg"));
        Assert.False(Parse(Allow("s3:GetObject", "arn:aws:s3:::photos/*"))
            .IsAllowedForAnonymous("s3:GetObject", "photos", "a.jpg"));

        // The identity view keeps ignoring Principal, so a key's own policy is unchanged.
        Assert.True(Parse(namedPrincipal).IsAllowed("s3:GetObject", "photos", "a.jpg"));
    }

    [Fact]
    public void AnonymousEvaluationAcceptsAnAwsStarAndWildcardActions()
    {
        var policy = """
            {"Statement":[{"Effect":"Allow","Principal":{"AWS":["*"]},"Action":"s3:Get*","Resource":"arn:aws:s3:::photos/*"}]}
            """;

        var parsed = Parse(policy);

        Assert.True(parsed.IsAllowedForAnonymous("s3:GetObject", "photos", "a/b.jpg"));
        Assert.False(parsed.IsAllowedForAnonymous("s3:PutObject", "photos", "a.jpg"));
    }

    [Fact]
    public void AnonymousExplicitDenyOverridesAllow()
    {
        var policy = """
            {"Statement":[
              {"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"},
              {"Effect":"Deny","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/private/*"}
            ]}
            """;

        var parsed = Parse(policy);

        Assert.True(parsed.IsAllowedForAnonymous("s3:GetObject", "photos", "a.jpg"));
        Assert.False(parsed.IsAllowedForAnonymous("s3:GetObject", "photos", "private/a.jpg"));
    }

    [Fact]
    public void AnonymousEvaluationDeniesWhenAnyStatementHasACondition()
    {
        var policy = """
            {"Statement":[
              {"Effect":"Allow","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"},
              {"Effect":"Deny","Principal":"*","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/private/*","Condition":{"IpAddress":{"aws:SourceIp":"10.0.0.0/8"}}}
            ]}
            """;

        var parsed = Parse(policy);

        Assert.False(parsed.IsAllowedForAnonymous("s3:GetObject", "photos", "a.jpg"));
        Assert.True(parsed.IsAllowed("s3:GetObject", "photos", "a.jpg"));
    }

    private static S3Policy Parse(string json)
    {
        Assert.True(S3Policy.TryParse(json, out var policy, out var error), error);
        return policy!;
    }

    private static string Allow(string action, string resource)
        => $$"""
            {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"{{action}}","Resource":"{{resource}}"}]}
            """;
}
