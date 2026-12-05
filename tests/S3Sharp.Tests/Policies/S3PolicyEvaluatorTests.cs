using S3Sharp.Protocol.S3.Policies;
using Xunit;

namespace S3Sharp.Tests.Policies;

/// <summary>
/// A session may only do what both its own policy and the issuing key's policy
/// allow, so these cases pin the intersection and its fallbacks.
/// </summary>
public sealed class S3PolicyEvaluatorTests
{
    private const string SessionPolicy = """
        {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/2024/*"}]}
        """;

    private const string ParentPolicy = """
        {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"}]}
        """;

    private const string AllowEverything = """
        {"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"s3:*","Resource":"arn:aws:s3:::*"}]}
        """;

    private const string DenyDeleteOverAllowAll = """
        {"Version":"2012-10-17","Statement":[
          {"Effect":"Allow","Action":"s3:*","Resource":"arn:aws:s3:::*"},
          {"Effect":"Deny","Action":"s3:DeleteObject","Resource":"arn:aws:s3:::photos/*"}
        ]}
        """;

    [Theory]
    [InlineData("photos", "2024/a.jpg", true)]
    [InlineData("photos", "2023/a.jpg", false)]
    [InlineData("videos", "2024/a.jpg", false)]
    public void TheEffectivePermissionIsTheIntersection(string bucket, string key, bool expected)
    {
        Assert.Equal(
            expected,
            S3PolicyEvaluator.IsAllowed("s3:GetObject", bucket, key, SessionPolicy, ParentPolicy));
    }

    [Fact]
    public void EitherPolicyCanDeny()
    {
        Assert.True(S3PolicyEvaluator.IsAllowed(
            "s3:GetObject", "photos", "2024/a.jpg", AllowEverything, DenyDeleteOverAllowAll));
        Assert.False(S3PolicyEvaluator.IsAllowed(
            "s3:DeleteObject", "photos", "2024/a.jpg", AllowEverything, DenyDeleteOverAllowAll));
        Assert.False(S3PolicyEvaluator.IsAllowed(
            "s3:DeleteObject", "photos", "2024/a.jpg", DenyDeleteOverAllowAll, AllowEverything));
    }

    [Fact]
    public void AMissingPolicyAtEitherLevelIsUnrestricted()
    {
        Assert.True(S3PolicyEvaluator.IsAllowed(
            "s3:GetObject", "photos", "2024/a.jpg", sessionPolicyJson: null, parentPolicyJson: null));
        Assert.True(S3PolicyEvaluator.IsAllowed(
            "s3:GetObject", "photos", "2024/a.jpg", sessionPolicyJson: null, parentPolicyJson: ParentPolicy));
        Assert.True(S3PolicyEvaluator.IsAllowed(
            "s3:GetObject", "photos", "2024/a.jpg", SessionPolicy, parentPolicyJson: null));
    }

    [Fact]
    public void ACorruptPolicyDeniesEverything()
    {
        Assert.False(S3PolicyEvaluator.IsAllowed(
            "s3:GetObject", "photos", "2024/a.jpg", sessionPolicyJson: "{not json", parentPolicyJson: null));
        Assert.False(S3PolicyEvaluator.IsAllowed(
            "s3:GetObject", "photos", "2024/a.jpg", sessionPolicyJson: null, parentPolicyJson: "{not json"));
    }
}
