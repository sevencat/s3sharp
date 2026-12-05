using System.Globalization;
using S3Sharp.Hosting;
using S3Sharp.Protocol.S3.Serialization;
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Exercises the single authentication gate the S3 data plane calls: static
/// keys, temporary sessions, expiry, revocation and signature failures must each
/// produce the S3 error code AWS clients expect.
/// </summary>
public sealed class S3RequestAuthenticatorTests : IAsyncLifetime
{
    private const string ParentAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string ParentSecret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string SessionAccessKeyId = "ASIASESSIONKEY000001";
    private const string SessionSecret = "session-secret-key-0123456789abcdefghij";
    private const string OtherAccessKeyId = "ASIAOTHERKEY00000001";
    private const string PolicyJson = """{"Version":"2012-10-17","Statement":[]}""";
    private const string HostName = "localhost:5000";
    private const string Region = "us-east-1";

    private static readonly DateTimeOffset Timestamp = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly string DateStamp = Timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    private static readonly string AmzDate = Timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
    private static readonly string EmptyPayloadHash = SigV4CanonicalRequest.ComputeSha256Hex(string.Empty);

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-auth-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;
    private readonly FixedTimeProvider _time = new(Timestamp);
    private readonly S3RequestAuthenticator _authenticator;

    public S3RequestAuthenticatorTests()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });
        _authenticator = new S3RequestAuthenticator(_store, _time);

        _store.PutAccessKeyAsync(
                new AccessKeyRecord(
                    ParentAccessKeyId,
                    ParentSecret,
                    AccessKeyStatus.Enabled,
                    IsRoot: true,
                    "test",
                    Timestamp.ToUnixTimeMilliseconds(),
                    ExpiresAtMs: null))
            .GetAwaiter()
            .GetResult();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                await Task.Delay(20);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(20);
            }
        }
    }

    [Fact]
    public async Task StaticAccessKeyWithoutToken_IsAuthenticated()
    {
        var result = await _authenticator.AuthenticateAsync(Sign(ParentAccessKeyId, ParentSecret));

        Assert.True(result.Succeeded, result.Error?.Code);
        Assert.Equal(ParentAccessKeyId, result.Identity!.AccessKeyId);
        Assert.True(result.Identity.IsRoot);
        Assert.False(result.Identity.IsTemporary);
        Assert.Null(result.Identity.ParentAccessKeyId);
        Assert.Null(result.Identity.PolicyJson);
    }

    [Fact]
    public async Task TemporaryCredential_ReportsItsParentAndPolicy()
    {
        await PutSessionAsync(SessionAccessKeyId, SessionSecret, "token-1", Timestamp.AddHours(1), PolicyJson);

        var result = await _authenticator.AuthenticateAsync(
            Sign(SessionAccessKeyId, SessionSecret, sessionToken: "token-1"));

        Assert.True(result.Succeeded, result.Error?.Code);
        Assert.Equal(SessionAccessKeyId, result.Identity!.AccessKeyId);
        Assert.False(result.Identity.IsRoot);
        Assert.True(result.Identity.IsTemporary);
        Assert.Equal(ParentAccessKeyId, result.Identity.ParentAccessKeyId);
        Assert.Equal(PolicyJson, result.Identity.PolicyJson);
    }

    [Fact]
    public async Task ExpiredSessionToken_ReturnsExpiredToken()
    {
        await PutSessionAsync(SessionAccessKeyId, SessionSecret, "token-1", Timestamp.AddSeconds(-1));

        var result = await _authenticator.AuthenticateAsync(
            Sign(SessionAccessKeyId, SessionSecret, sessionToken: "token-1"));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.ExpiredToken, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task UnknownSessionToken_ReturnsInvalidToken()
    {
        var result = await _authenticator.AuthenticateAsync(
            Sign(SessionAccessKeyId, SessionSecret, sessionToken: "forged-token"));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.InvalidToken, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task SessionTokenForAnotherAccessKey_ReturnsInvalidToken()
    {
        await PutSessionAsync(OtherAccessKeyId, SessionSecret, "token-1", Timestamp.AddHours(1));

        var result = await _authenticator.AuthenticateAsync(
            Sign(SessionAccessKeyId, SessionSecret, sessionToken: "token-1"));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.InvalidToken, result.Error!.Code);
    }

    [Fact]
    public async Task DisabledAccessKey_ReturnsAccessDenied()
    {
        await PutKeyAsync(SessionAccessKeyId, SessionSecret, AccessKeyStatus.Disabled);

        var result = await _authenticator.AuthenticateAsync(Sign(SessionAccessKeyId, SessionSecret));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.AccessDenied, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task ExpiredAccessKey_ReturnsAccessDenied()
    {
        await PutKeyAsync(
            SessionAccessKeyId,
            SessionSecret,
            AccessKeyStatus.Enabled,
            Timestamp.AddSeconds(-1).ToUnixTimeMilliseconds());

        var result = await _authenticator.AuthenticateAsync(Sign(SessionAccessKeyId, SessionSecret));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.AccessDenied, result.Error!.Code);
    }

    [Fact]
    public async Task DisablingTheParentRevokesItsSessions()
    {
        await PutSessionAsync(SessionAccessKeyId, SessionSecret, "token-1", Timestamp.AddHours(1));
        await PutKeyAsync(ParentAccessKeyId, ParentSecret, AccessKeyStatus.Disabled);

        var result = await _authenticator.AuthenticateAsync(
            Sign(SessionAccessKeyId, SessionSecret, sessionToken: "token-1"));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.AccessDenied, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task RevokingTheSessionTokenTakesEffectOnTheNextRequest()
    {
        await PutSessionAsync(SessionAccessKeyId, SessionSecret, "token-1", Timestamp.AddHours(1));

        var before = await _authenticator.AuthenticateAsync(
            Sign(SessionAccessKeyId, SessionSecret, sessionToken: "token-1"));
        Assert.True(before.Succeeded, before.Error?.Code);

        Assert.True(await _store.DeleteStsSessionAsync("token-1"));

        var after = await _authenticator.AuthenticateAsync(
            Sign(SessionAccessKeyId, SessionSecret, sessionToken: "token-1"));
        Assert.False(after.Succeeded);
        Assert.Equal(S3ErrorCodes.InvalidToken, after.Error!.Code);
    }

    [Fact]
    public async Task WrongSecret_ReturnsSignatureDoesNotMatch()
    {
        var result = await _authenticator.AuthenticateAsync(
            Sign(ParentAccessKeyId, secretAccessKey: "not-the-right-secret"));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.SignatureDoesNotMatch, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task UnknownAccessKey_ReturnsInvalidAccessKeyId()
    {
        var result = await _authenticator.AuthenticateAsync(
            Sign(OtherAccessKeyId, SessionSecret));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.InvalidAccessKeyId, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task UnsignedRequest_IsAuthenticatedAsAnonymous()
    {
        var result = await _authenticator.AuthenticateAsync(new SigV4Request("GET", "/bucket/key"));

        Assert.True(result.Succeeded);
        Assert.True(result.Identity!.IsAnonymous);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task UnsignedRequestWithASessionToken_IsRejected()
    {
        var request = new SigV4Request(
            "GET",
            "/bucket/key",
            headers: new[] { new KeyValuePair<string, string>("x-amz-security-token", "token") });

        var result = await _authenticator.AuthenticateAsync(request);

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.AccessDenied, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task MalformedAuthorizationHeader_ReturnsAuthorizationHeaderMalformed()
    {
        var request = new SigV4Request(
            "GET",
            "/bucket/key",
            headers: new[] { new KeyValuePair<string, string>("Authorization", "Bearer token") });

        var result = await _authenticator.AuthenticateAsync(request);

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.AuthorizationHeaderMalformed, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task PresignedUrlWithSessionToken_IsAuthenticated()
    {
        await PutSessionAsync(SessionAccessKeyId, SessionSecret, "token-1", Timestamp.AddHours(1));

        var result = await _authenticator.AuthenticateAsync(
            Presign(SessionAccessKeyId, SessionSecret, sessionToken: "token-1"));

        Assert.True(result.Succeeded, result.Error?.Code);
        Assert.Equal(SessionAccessKeyId, result.Identity!.AccessKeyId);
        Assert.Equal(ParentAccessKeyId, result.Identity.ParentAccessKeyId);
    }

    [Fact]
    public async Task ExpiredPresignedUrl_ReturnsAccessDenied()
    {
        _time.Now = Timestamp.AddSeconds(120);

        var result = await _authenticator.AuthenticateAsync(
            Presign(ParentAccessKeyId, ParentSecret, expiresInSeconds: 60));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.AccessDenied, result.Error!.Code);
        Assert.Equal(403, result.Error.StatusCode);
    }

    [Fact]
    public async Task ExpectedPayloadHashThatDoesNotMatchTheHeader_ReturnsSignatureDoesNotMatch()
    {
        var result = await _authenticator.AuthenticateAsync(
            Sign(ParentAccessKeyId, ParentSecret),
            expectedPayloadHash: SigV4CanonicalRequest.ComputeSha256Hex("a different body"));

        Assert.False(result.Succeeded);
        Assert.Equal(S3ErrorCodes.SignatureDoesNotMatch, result.Error!.Code);
    }

    private async Task PutKeyAsync(
        string accessKeyId,
        string secretAccessKey,
        AccessKeyStatus status,
        long? expiresAtMs = null)
    {
        await _store.PutAccessKeyAsync(
            new AccessKeyRecord(
                accessKeyId,
                secretAccessKey,
                status,
                IsRoot: false,
                "test",
                Timestamp.ToUnixTimeMilliseconds(),
                expiresAtMs));
    }

    private async Task PutSessionAsync(
        string accessKeyId,
        string secretAccessKey,
        string sessionToken,
        DateTimeOffset expiresAt,
        string? policyJson = null)
    {
        await _store.CreateStsSessionAsync(
            new StsSessionRecord(
                sessionToken,
                accessKeyId,
                secretAccessKey,
                ParentAccessKeyId,
                Timestamp.ToUnixTimeMilliseconds(),
                expiresAt.ToUnixTimeMilliseconds(),
                policyJson));
    }

    /// <summary>Builds a correctly header-signed <c>GET</c> for the fixed clock.</summary>
    private static SigV4Request Sign(
        string accessKeyId,
        string secretAccessKey,
        string? sessionToken = null,
        string path = "/bucket/key")
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Host", HostName),
            new("x-amz-content-sha256", EmptyPayloadHash),
            new("x-amz-date", AmzDate),
        };

        var signedHeaders = new List<string> { "host", "x-amz-content-sha256", "x-amz-date" };
        if (sessionToken is not null)
        {
            headers.Add(new("x-amz-security-token", sessionToken));
            signedHeaders.Add("x-amz-security-token");
        }

        var unsigned = new SigV4Request("GET", path, headers: headers);
        var canonical = SigV4CanonicalRequest.Build(unsigned, signedHeaders, EmptyPayloadHash);
        var scope = new SigV4CredentialScope(accessKeyId, DateStamp, Region, "s3");
        var stringToSign = SigV4SigningKey.BuildStringToSign(AmzDate, scope, canonical);
        var signature = SigV4SigningKey.ComputeSignature(
            SigV4SigningKey.Derive(secretAccessKey, DateStamp, Region, "s3"),
            stringToSign);

        headers.Add(new(
            "Authorization",
            $"AWS4-HMAC-SHA256 Credential={accessKeyId}/{DateStamp}/{Region}/s3/aws4_request, "
            + $"SignedHeaders={string.Join(';', signedHeaders)}, Signature={signature}"));

        return new SigV4Request("GET", path, headers: headers);
    }

    /// <summary>Builds a correctly query-signed URL for the fixed clock.</summary>
    private static SigV4Request Presign(
        string accessKeyId,
        string secretAccessKey,
        string? sessionToken = null,
        int expiresInSeconds = 300,
        string path = "/bucket/key")
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("X-Amz-Algorithm", "AWS4-HMAC-SHA256"),
            new("X-Amz-Credential", $"{accessKeyId}/{DateStamp}/{Region}/s3/aws4_request"),
            new("X-Amz-Date", AmzDate),
            new("X-Amz-Expires", expiresInSeconds.ToString(CultureInfo.InvariantCulture)),
            new("X-Amz-SignedHeaders", "host"),
        };

        if (sessionToken is not null)
        {
            query.Add(new("X-Amz-Security-Token", sessionToken));
        }

        var headers = new[] { new KeyValuePair<string, string>("Host", HostName) };
        var unsigned = new SigV4Request("GET", path, query, headers);
        var canonical = SigV4CanonicalRequest.Build(
            unsigned,
            new[] { "host" },
            SigV4PresignedRequest.UnsignedPayload,
            isPresigned: true);
        var scope = new SigV4CredentialScope(accessKeyId, DateStamp, Region, "s3");
        var stringToSign = SigV4SigningKey.BuildStringToSign(AmzDate, scope, canonical);
        var signature = SigV4SigningKey.ComputeSignature(
            SigV4SigningKey.Derive(secretAccessKey, DateStamp, Region, "s3"),
            stringToSign);

        var signedQuery = new List<KeyValuePair<string, string>>(query)
        {
            new("X-Amz-Signature", signature),
        };

        return new SigV4Request("GET", path, signedQuery, headers);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public FixedTimeProvider(DateTimeOffset now)
        {
            Now = now;
        }

        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
