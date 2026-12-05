using S3Sharp.Protocol.S3.Signing;
using Xunit;

namespace S3Sharp.Tests.Signing;

public sealed class SigV4VerifierTests
{
    private const string AccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string SecretAccessKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
    private const string PutPayloadHash = "44ce7dd67c959e0d3524ffac1771dfbba87d2b6b4b4e99e42034a8b803f8b072";

    private static readonly DateTimeOffset Timestamp = new(2013, 5, 24, 0, 0, 0, TimeSpan.Zero);

    private const string GetAuthorization =
        "AWS4-HMAC-SHA256 " +
        "Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, " +
        "SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, " +
        "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41";

    private const string PutAuthorization =
        "AWS4-HMAC-SHA256 " +
        "Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, " +
        "SignedHeaders=date;host;x-amz-content-sha256;x-amz-date;x-amz-storage-class, " +
        "Signature=98ad721746da40c64f1a55b78f14c238d841ea1380cd77a1b5971af0ece108bd";

    private const string PresignedSignature =
        "ad4bfd320a7d4c7d3ce3404ed7f76e5b0037021df1af49ea7ab63d59a885c217";

    [Fact]
    public void GetObject_MatchesAwsDocumentationExample()
    {
        var request = CreateGetRequest();
        Assert.True(SigV4AuthorizationHeader.TryParse(GetAuthorization, out var header));
        Assert.NotNull(header);

        var canonical = SigV4CanonicalRequest.Build(request, header!.SignedHeaders, EmptyPayloadHash);
        Assert.Equal(ExpectedGetCanonicalRequest, canonical);

        var result = SigV4Verifier.VerifyHeader(request, header, SecretAccessKey, now: Timestamp);

        Assert.True(result.IsValid, result.Message);
    }

    [Fact]
    public void PutObject_MatchesAwsDocumentationExample()
    {
        var request = new SigV4Request(
            "PUT",
            "/test$file.text",
            headers: new[]
            {
                Pair("Date", "Fri, 24 May 2013 00:00:00 GMT"),
                Pair("Host", "examplebucket.s3.amazonaws.com"),
                Pair("x-amz-content-sha256", PutPayloadHash),
                Pair("x-amz-date", "20130524T000000Z"),
                Pair("x-amz-storage-class", "REDUCED_REDUNDANCY"),
            });

        Assert.True(SigV4AuthorizationHeader.TryParse(PutAuthorization, out var header));
        Assert.NotNull(header);

        var canonical = SigV4CanonicalRequest.Build(request, header!.SignedHeaders, PutPayloadHash);
        Assert.Equal(ExpectedPutCanonicalRequest, canonical);

        var result = SigV4Verifier.VerifyHeader(request, header, SecretAccessKey, now: Timestamp);

        Assert.True(result.IsValid, result.Message);
    }

    [Fact]
    public void Header_RejectsWrongSecret()
    {
        var request = CreateGetRequest();
        Assert.True(SigV4AuthorizationHeader.TryParse(GetAuthorization, out var header));

        var result = SigV4Verifier.VerifyHeader(
            request,
            header!,
            "not-the-secret",
            now: Timestamp);

        Assert.False(result.IsValid);
        Assert.Equal(SigV4Failure.SignatureMismatch, result.Failure);
    }

    [Fact]
    public void Header_RejectsClockSkew()
    {
        var request = CreateGetRequest();
        Assert.True(SigV4AuthorizationHeader.TryParse(GetAuthorization, out var header));

        var result = SigV4Verifier.VerifyHeader(
            request,
            header!,
            SecretAccessKey,
            now: Timestamp.AddMinutes(16));

        Assert.False(result.IsValid);
        Assert.Equal(SigV4Failure.ClockSkew, result.Failure);
    }

    [Fact]
    public void Header_RejectsMissingSignedHeader()
    {
        var request = new SigV4Request(
            "GET",
            "/test.txt",
            headers: new[]
            {
                Pair("Host", "examplebucket.s3.amazonaws.com"),
                Pair("x-amz-content-sha256", EmptyPayloadHash),
                Pair("x-amz-date", "20130524T000000Z"),
            });

        Assert.True(SigV4AuthorizationHeader.TryParse(GetAuthorization, out var header));

        var result = SigV4Verifier.VerifyHeader(request, header!, SecretAccessKey, now: Timestamp);

        Assert.False(result.IsValid);
        Assert.Equal(SigV4Failure.MissingSignedHeader, result.Failure);
    }

    [Fact]
    public void Header_RejectsBodyThatDoesNotMatchDeclaredHash()
    {
        var request = CreateGetRequest();
        Assert.True(SigV4AuthorizationHeader.TryParse(GetAuthorization, out var header));

        var result = SigV4Verifier.VerifyHeader(
            request,
            header!,
            SecretAccessKey,
            expectedPayloadHash: PutPayloadHash,
            now: Timestamp);

        Assert.False(result.IsValid);
        Assert.Equal(SigV4Failure.PayloadHashMismatch, result.Failure);
    }

    [Fact]
    public void Header_RejectsCredentialsScopedToAnotherRegion()
    {
        var request = CreateGetRequest();
        Assert.True(SigV4AuthorizationHeader.TryParse(GetAuthorization, out var header));

        var result = SigV4Verifier.VerifyHeader(
            request,
            header!,
            SecretAccessKey,
            new SigV4VerificationOptions { ExpectedRegion = "eu-west-1" },
            now: Timestamp);

        Assert.False(result.IsValid);
        Assert.Equal(SigV4Failure.ScopeMismatch, result.Failure);
    }

    [Fact]
    public void Presigned_MatchesReferenceSignature()
    {
        var request = CreatePresignedRequest();
        Assert.True(SigV4PresignedRequest.TryParse(request.Query, out var presigned));
        Assert.NotNull(presigned);

        var canonical = SigV4CanonicalRequest.Build(
            request,
            presigned!.SignedHeaders,
            presigned.PayloadHash,
            isPresigned: true);
        Assert.Equal(ExpectedPresignedCanonicalRequest, canonical);

        var result = SigV4Verifier.VerifyPresigned(request, presigned, SecretAccessKey, now: Timestamp);

        Assert.True(result.IsValid, result.Message);
    }

    [Fact]
    public void Presigned_RejectsExpiredUrl()
    {
        var request = CreatePresignedRequest();
        Assert.True(SigV4PresignedRequest.TryParse(request.Query, out var presigned));

        var result = SigV4Verifier.VerifyPresigned(
            request,
            presigned!,
            SecretAccessKey,
            now: Timestamp.AddSeconds(86401));

        Assert.False(result.IsValid);
        Assert.Equal(SigV4Failure.PresignExpired, result.Failure);
    }

    [Fact]
    public void Presigned_RejectsLifetimeLongerThanPolicy()
    {
        var request = CreatePresignedRequest();
        Assert.True(SigV4PresignedRequest.TryParse(request.Query, out var presigned));

        var result = SigV4Verifier.VerifyPresigned(
            request,
            presigned!,
            SecretAccessKey,
            new SigV4VerificationOptions { MaxPresignLifetime = TimeSpan.FromHours(1) },
            now: Timestamp);

        Assert.False(result.IsValid);
        Assert.Equal(SigV4Failure.InvalidExpiry, result.Failure);
    }

    [Fact]
    public void Presigned_RejectsWrongSignature()
    {
        var request = CreatePresignedRequest(PrependToSignature("0"));
        Assert.True(SigV4PresignedRequest.TryParse(request.Query, out var presigned));

        var result = SigV4Verifier.VerifyPresigned(request, presigned!, SecretAccessKey, now: Timestamp);

        Assert.False(result.IsValid);
        Assert.Equal(SigV4Failure.SignatureMismatch, result.Failure);
    }

    [Fact]
    public void Presigned_RejectsOutOfRangeExpiry()
    {
        var zero = CreatePresignedRequest(expires: "0");
        Assert.False(SigV4PresignedRequest.TryParse(zero.Query, out _));

        var tooLong = CreatePresignedRequest(expires: "604801");
        Assert.False(SigV4PresignedRequest.TryParse(tooLong.Query, out _));
    }

    [Fact]
    public void AuthorizationHeader_RejectsMalformedValues()
    {
        Assert.False(SigV4AuthorizationHeader.TryParse(null, out _));
        Assert.False(SigV4AuthorizationHeader.TryParse("Basic abc", out _));
        Assert.False(SigV4AuthorizationHeader.TryParse(
            "AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, " +
            "SignedHeaders=host;x-amz-date",
            out _));
        Assert.False(SigV4AuthorizationHeader.TryParse(
            "AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, " +
            "SignedHeaders=host;x-amz-date, Signature=abc",
            out _));
    }

    [Fact]
    public void CanonicalRequest_EncodesPathSegmentsButKeepsSlashes()
    {
        var request = new SigV4Request(
            "GET",
            "/bucket/a b/c+d",
            headers: new[] { Pair("Host", "examplebucket.s3.amazonaws.com") });

        var canonical = SigV4CanonicalRequest.Build(
            request,
            new[] { "host" },
            SigV4PresignedRequest.UnsignedPayload);

        Assert.StartsWith("GET\n/bucket/a%20b/c%2Bd\n", canonical, StringComparison.Ordinal);
    }

    [Fact]
    public void CanonicalRequest_SortsAndEncodesQueryParameters()
    {
        var request = new SigV4Request(
            "GET",
            "/bucket",
            new[]
            {
                Pair("z", "1"),
                Pair("a", "2 3"),
                Pair("a", "1"),
                Pair("X", "/"),
            },
            new[] { Pair("Host", "examplebucket.s3.amazonaws.com") });

        var canonical = SigV4CanonicalRequest.Build(
            request,
            new[] { "host" },
            SigV4PresignedRequest.UnsignedPayload);

        Assert.Contains("\nX=%2F&a=1&a=2%203&z=1\n", canonical, StringComparison.Ordinal);
    }

    [Fact]
    public void CredentialScope_RequiresBasicDateAndAws4RequestTerminator()
    {
        Assert.True(SigV4CredentialScope.TryParseCredential(
            "AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request",
            out var scope));
        Assert.Equal("us-east-1", scope.Region);

        Assert.False(SigV4CredentialScope.TryParseCredential(
            "AKIAIOSFODNN7EXAMPLE/2013-05-24/us-east-1/s3/aws4_request",
            out _));
        Assert.False(SigV4CredentialScope.TryParseCredential(
            "AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/terminator",
            out _));
    }

    private static SigV4Request CreateGetRequest()
        => new(
            "GET",
            "/test.txt",
            headers: new[]
            {
                Pair("Host", "examplebucket.s3.amazonaws.com"),
                Pair("Range", "bytes=0-9"),
                Pair("x-amz-content-sha256", EmptyPayloadHash),
                Pair("x-amz-date", "20130524T000000Z"),
            });

    private static SigV4Request CreatePresignedRequest(
        string signature = PresignedSignature,
        string expires = "86400")
        => new(
            "GET",
            "/",
            new[]
            {
                Pair("X-Amz-Algorithm", "AWS4-HMAC-SHA256"),
                Pair("X-Amz-Credential", "AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request"),
                Pair("X-Amz-Date", "20130524T000000Z"),
                Pair("X-Amz-Expires", expires),
                Pair("X-Amz-SignedHeaders", "host"),
                Pair("X-Amz-Signature", signature),
                Pair("lifecycle", string.Empty),
            },
            new[] { Pair("Host", "examplebucket.s3.amazonaws.com") });

    private static string PrependToSignature(string prefix)
        => prefix + PresignedSignature[1..];

    private static KeyValuePair<string, string> Pair(string name, string value)
        => new(name, value);

    private const string ExpectedGetCanonicalRequest =
        "GET\n" +
        "/test.txt\n" +
        "\n" +
        "host:examplebucket.s3.amazonaws.com\n" +
        "range:bytes=0-9\n" +
        "x-amz-content-sha256:" + EmptyPayloadHash + "\n" +
        "x-amz-date:20130524T000000Z\n" +
        "\n" +
        "host;range;x-amz-content-sha256;x-amz-date\n" +
        EmptyPayloadHash;

    private const string ExpectedPutCanonicalRequest =
        "PUT\n" +
        "/test%24file.text\n" +
        "\n" +
        "date:Fri, 24 May 2013 00:00:00 GMT\n" +
        "host:examplebucket.s3.amazonaws.com\n" +
        "x-amz-content-sha256:" + PutPayloadHash + "\n" +
        "x-amz-date:20130524T000000Z\n" +
        "x-amz-storage-class:REDUCED_REDUNDANCY\n" +
        "\n" +
        "date;host;x-amz-content-sha256;x-amz-date;x-amz-storage-class\n" +
        PutPayloadHash;

    private const string ExpectedPresignedCanonicalRequest =
        "GET\n" +
        "/\n" +
        "X-Amz-Algorithm=AWS4-HMAC-SHA256" +
        "&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20130524%2Fus-east-1%2Fs3%2Faws4_request" +
        "&X-Amz-Date=20130524T000000Z" +
        "&X-Amz-Expires=86400" +
        "&X-Amz-SignedHeaders=host" +
        "&lifecycle=\n" +
        "host:examplebucket.s3.amazonaws.com\n" +
        "\n" +
        "host\n" +
        SigV4PresignedRequest.UnsignedPayload;
}
