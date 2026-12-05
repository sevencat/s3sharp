using S3Sharp.Protocol.S3.Signing;
using Xunit;

namespace S3Sharp.Tests.Signing;

public sealed class SigV4RequestSignerTests
{
    private const string AccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string SecretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Region = "us-east-1";
    private const string Host = "examplebucket.s3.amazonaws.com";

    private static readonly DateTimeOffset Timestamp = new(2013, 5, 24, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Get_ProducesUrlThatVerifies()
    {
        var presigned = SigV4RequestSigner.Sign(
            "GET",
            "https",
            Host,
            "/photos/cat.jpg",
            new[] { Pair("versionId", "3/L4kqtJlcpXroDTDmJ+rmSpXd3dIbrHY+MTRCxf3vjVBH40Nr8X8gdRQBpUMLUo") },
            Region,
            AccessKeyId,
            SecretAccessKey,
            TimeSpan.FromHours(1),
            timestamp: Timestamp);

        AssertStartsWith("https://" + Host + "/photos/cat.jpg?", presigned.Url);
        Assert.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", presigned.Url, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Expires=3600", presigned.Url, StringComparison.Ordinal);
        Assert.Contains("X-Amz-SignedHeaders=host", presigned.Url, StringComparison.Ordinal);
        Assert.Contains("X-Amz-Content-Sha256=UNSIGNED-PAYLOAD", presigned.Url, StringComparison.Ordinal);

        Assert.True(SigV4PresignedRequest.TryParse(presigned.Query, out var parsed));
        Assert.NotNull(parsed);

        var request = CreateRequest("GET", "/photos/cat.jpg", presigned);
        var result = SigV4Verifier.VerifyPresigned(request, parsed!, SecretAccessKey, now: Timestamp);

        Assert.True(result.IsValid, result.Message);
    }

    [Fact]
    public void Put_ProducesUrlThatVerifies()
    {
        var presigned = SigV4RequestSigner.Sign(
            "PUT",
            "https",
            Host,
            "/photos/cat.jpg",
            query: null,
            Region,
            AccessKeyId,
            SecretAccessKey,
            TimeSpan.FromMinutes(15),
            timestamp: Timestamp);

        Assert.Contains("X-Amz-Expires=900", presigned.Url, StringComparison.Ordinal);

        Assert.True(SigV4PresignedRequest.TryParse(presigned.Query, out var parsed));
        var request = CreateRequest("PUT", "/photos/cat.jpg", presigned);
        var result = SigV4Verifier.VerifyPresigned(request, parsed!, SecretAccessKey, now: Timestamp);

        Assert.True(result.IsValid, result.Message);
    }

    [Fact]
    public void SessionToken_IsCarriedAndSigned()
    {
        var presigned = SigV4RequestSigner.Sign(
            "GET",
            "https",
            Host,
            "/photos/cat.jpg",
            query: null,
            Region,
            AccessKeyId,
            SecretAccessKey,
            TimeSpan.FromHours(1),
            sessionToken: "FQoGZXIvYXdzEBYaDNF",
            timestamp: Timestamp);

        Assert.Contains("X-Amz-Security-Token=FQoGZXIvYXdzEBYaDNF", presigned.Url, StringComparison.Ordinal);

        Assert.True(SigV4PresignedRequest.TryParse(presigned.Query, out var parsed));
        var request = CreateRequest("GET", "/photos/cat.jpg", presigned);
        var result = SigV4Verifier.VerifyPresigned(request, parsed!, SecretAccessKey, now: Timestamp);

        Assert.True(result.IsValid, result.Message);
    }

    [Fact]
    public void QueryValue_IsPercentEncodedInUrlAndVerifies()
    {
        var presigned = SigV4RequestSigner.Sign(
            "GET",
            "https",
            Host,
            "/photos/cat.jpg",
            new[] { Pair("prefix", "a b/c+d") },
            Region,
            AccessKeyId,
            SecretAccessKey,
            TimeSpan.FromHours(1),
            timestamp: Timestamp);

        Assert.Contains("prefix=a%20b%2Fc%2Bd", presigned.Url, StringComparison.Ordinal);

        Assert.True(SigV4PresignedRequest.TryParse(presigned.Query, out var parsed));
        var request = CreateRequest("GET", "/photos/cat.jpg", presigned);
        var result = SigV4Verifier.VerifyPresigned(request, parsed!, SecretAccessKey, now: Timestamp);

        Assert.True(result.IsValid, result.Message);
    }

    [Fact]
    public void Expiry_OutsideProtocolRangeIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Sign(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => Sign(TimeSpan.FromSeconds(604801)));
    }

    [Fact]
    public void Query_WithGeneratedParameterIsRejected()
    {
        Assert.Throws<ArgumentException>(() => SigV4RequestSigner.Sign(
            "GET",
            "https",
            Host,
            "/photos/cat.jpg",
            new[] { Pair("X-Amz-Date", "20130524T000000Z") },
            Region,
            AccessKeyId,
            SecretAccessKey,
            TimeSpan.FromHours(1),
            timestamp: Timestamp));
    }

    private static SigV4PresignedUrl Sign(TimeSpan expiresIn)
        => SigV4RequestSigner.Sign(
            "GET",
            "https",
            Host,
            "/photos/cat.jpg",
            query: null,
            Region,
            AccessKeyId,
            SecretAccessKey,
            expiresIn,
            timestamp: Timestamp);

    private static SigV4Request CreateRequest(string method, string path, SigV4PresignedUrl presigned)
        => new(method, path, presigned.Query, new[] { Pair("Host", Host) });

    private static void AssertStartsWith(string expected, string actual)
        => Assert.StartsWith(expected, actual, StringComparison.Ordinal);

    private static KeyValuePair<string, string> Pair(string name, string value)
        => new(name, value);
}
