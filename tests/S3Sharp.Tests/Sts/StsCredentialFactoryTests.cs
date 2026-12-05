using S3Sharp.Protocol.S3.Sts;
using Xunit;

namespace S3Sharp.Tests.Sts;

public sealed class StsCredentialFactoryTests
{
    private static readonly DateTimeOffset Now = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);

    [Fact]
    public void Create_UsesTheAsiaPrefixAndDocumentedLengths()
    {
        var credentials = StsCredentialFactory.Create(Now, 3600);

        Assert.StartsWith("ASIA", credentials.AccessKeyId, StringComparison.Ordinal);
        Assert.Equal(StsCredentialFactory.AccessKeyIdLength, credentials.AccessKeyId.Length);
        Assert.Equal(StsCredentialFactory.SecretAccessKeyLength, credentials.SecretAccessKey.Length);
        Assert.False(string.IsNullOrWhiteSpace(credentials.SessionToken));
        Assert.Equal(Now.AddSeconds(3600), credentials.Expiration);
    }

    [Fact]
    public void Create_ProducesDistinctCredentials()
    {
        var first = StsCredentialFactory.Create(Now, 900);
        var second = StsCredentialFactory.Create(Now, 900);

        Assert.NotEqual(first.AccessKeyId, second.AccessKeyId);
        Assert.NotEqual(first.SecretAccessKey, second.SecretAccessKey);
        Assert.NotEqual(first.SessionToken, second.SessionToken);
    }

    [Fact]
    public void SessionToken_IsUrlSafe()
    {
        for (var i = 0; i < 20; i++)
        {
            var token = StsCredentialFactory.CreateSessionToken();
            Assert.DoesNotContain('+', token);
            Assert.DoesNotContain('/', token);
            Assert.DoesNotContain('=', token);
        }
    }

    [Fact]
    public void Create_RejectsNonPositiveDuration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StsCredentialFactory.Create(Now, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => StsCredentialFactory.Create(Now, -1));
    }
}
