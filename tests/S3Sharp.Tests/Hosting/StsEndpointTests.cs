using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using S3Sharp.Hosting;
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Protocol.S3.Sts;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Exercises the STS branch end to end through the real dispatcher: a properly
/// signed <c>POST /sts</c> must return credentials and persist the session, and
/// every authentication failure must be an STS error document with its status.
/// </summary>
public sealed class StsEndpointTests : IAsyncLifetime
{
    private const string ParentAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string ParentSecret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string HostName = "localhost:5000";
    private const string FormContentType = "application/x-www-form-urlencoded";
    private const string Region = "us-east-1";

    private const string SessionPolicy =
        """{"Version":"2012-10-17","Statement":[{"Effect":"Allow","Action":"s3:GetObject","Resource":"arn:aws:s3:::photos/*"}]}""";

    private static readonly DateTimeOffset Timestamp = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly string DateStamp = Timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    private static readonly string AmzDate = Timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
    private static readonly string[] SignedHeaderNames =
    {
        "content-type", "host", "x-amz-content-sha256", "x-amz-date",
    };

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-sts-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;

    public StsEndpointTests()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });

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
    public async Task AssumeRole_IssuesCredentialsAndPersistsTheSession()
    {
        var body =
            "Action=AssumeRole&Version=2011-06-15&RoleSessionName=deploy&DurationSeconds=3600&Policy="
            + Uri.EscapeDataString(SessionPolicy);

        var response = await SendAsync(body);

        Assert.True(response.Status == StatusCodes.Status200OK, response.Body);
        Assert.StartsWith("text/xml", response.ContentType, StringComparison.Ordinal);

        var document = XDocument.Parse(response.Body);
        var result = document.Root!.Element(StsXml.Namespace + "AssumeRoleResult")!;
        var credentials = result.Element(StsXml.Namespace + "Credentials")!;

        var accessKeyId = credentials.Element(StsXml.Namespace + "AccessKeyId")!.Value;
        var secret = credentials.Element(StsXml.Namespace + "SecretAccessKey")!.Value;
        var token = credentials.Element(StsXml.Namespace + "SessionToken")!.Value;
        var expiration = credentials.Element(StsXml.Namespace + "Expiration")!.Value;

        Assert.StartsWith("ASIA", accessKeyId, StringComparison.Ordinal);
        Assert.Equal(20, accessKeyId.Length);
        Assert.Equal(40, secret.Length);
        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal("2024-01-02T04:04:05Z", expiration);

        var session = await _store.FindStsSessionAsync(token);
        Assert.NotNull(session);
        Assert.Equal(accessKeyId, session!.AccessKeyId);
        Assert.Equal(secret, session.SecretAccessKey);
        Assert.Equal(ParentAccessKeyId, session.ParentAccessKeyId);
        Assert.Equal(Timestamp.AddSeconds(3600).ToUnixTimeMilliseconds(), session.ExpiresAtMs);
        Assert.Equal(SessionPolicy, session.PolicyJson);
    }

    [Fact]
    public async Task GetSessionToken_IssuesAnUnscopedSessionForTheSigningKey()
    {
        var response = await SendAsync("Action=GetSessionToken&DurationSeconds=7200");

        Assert.Equal(StatusCodes.Status200OK, response.Status);

        var document = XDocument.Parse(response.Body);
        var credentials = document.Root!
            .Element(StsXml.Namespace + "GetSessionTokenResult")!
            .Element(StsXml.Namespace + "Credentials")!;

        var accessKeyId = credentials.Element(StsXml.Namespace + "AccessKeyId")!.Value;
        var secret = credentials.Element(StsXml.Namespace + "SecretAccessKey")!.Value;
        var token = credentials.Element(StsXml.Namespace + "SessionToken")!.Value;

        Assert.StartsWith("ASIA", accessKeyId, StringComparison.Ordinal);
        Assert.Equal(40, secret.Length);
        Assert.Equal(
            "2024-01-02T05:04:05Z",
            credentials.Element(StsXml.Namespace + "Expiration")!.Value);

        var session = await _store.FindStsSessionAsync(token);
        Assert.NotNull(session);
        Assert.Equal(accessKeyId, session!.AccessKeyId);
        Assert.Equal(secret, session.SecretAccessKey);
        Assert.Equal(ParentAccessKeyId, session.ParentAccessKeyId);
        Assert.Null(session.PolicyJson);
        Assert.Equal(Timestamp.AddSeconds(7200).ToUnixTimeMilliseconds(), session.ExpiresAtMs);
    }

    [Fact]
    public async Task GetSessionToken_WithTemporaryCredentials_Returns403AccessDenied()
    {
        const string sessionAccessKeyId = "ASIATEMPSESSION00001";
        const string sessionSecret = "temporary-session-secret";
        const string sessionToken = "temp-token";

        await _store.CreateStsSessionAsync(
            new StsSessionRecord(
                sessionToken,
                sessionAccessKeyId,
                sessionSecret,
                ParentAccessKeyId,
                Timestamp.ToUnixTimeMilliseconds(),
                Timestamp.AddHours(1).ToUnixTimeMilliseconds(),
                PolicyJson: null));

        var response = await SendAsync(
            "Action=GetSessionToken",
            accessKey: sessionAccessKeyId,
            secret: sessionSecret,
            securityToken: sessionToken);

        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
        Assert.Equal(StsErrorCodes.AccessDenied, ErrorCodeOf(response));
    }

    [Fact]
    public async Task AssumeRole_ByRootWithoutPolicy_Returns403AccessDenied()
    {
        var response = await SendAsync("Action=AssumeRole&RoleSessionName=deploy");

        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
        Assert.Equal(StsErrorCodes.AccessDenied, ErrorCodeOf(response));
    }

    [Fact]
    public async Task AssumeRole_WithMalformedPolicy_Returns400MalformedPolicyDocument()
    {
        var response = await SendAsync(
            "Action=AssumeRole&RoleSessionName=deploy&Policy="
            + Uri.EscapeDataString("{\"Statement\":42}"));

        Assert.Equal(StatusCodes.Status400BadRequest, response.Status);
        Assert.Equal(StsErrorCodes.MalformedPolicyDocument, ErrorCodeOf(response));
    }

    [Fact]
    public async Task AssumeRole_PersistsTheSuppliedPolicy()
    {
        const string policy = "{\"Version\":\"2012-10-17\",\"Statement\":[]}";
        var body =
            "Action=AssumeRole&RoleSessionName=deploy&Policy=" + Uri.EscapeDataString(policy);

        var response = await SendAsync(body);
        Assert.Equal(StatusCodes.Status200OK, response.Status);

        var token = CredentialsOf(response).Element(StsXml.Namespace + "SessionToken")!.Value;
        var session = await _store.FindStsSessionAsync(token);
        Assert.Equal(policy, session!.PolicyJson);
    }

    [Fact]
    public async Task MissingAuthorization_Returns403MissingAuthenticationToken()
    {
        var response = await SendAsync("Action=AssumeRole&RoleSessionName=deploy", signed: false);

        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
        Assert.Equal(StsErrorCodes.MissingAuthenticationToken, ErrorCodeOf(response));
    }

    [Fact]
    public async Task MalformedAuthorization_Returns403IncompleteSignature()
    {
        var response = await SendAsync(
            "Action=AssumeRole&RoleSessionName=deploy",
            authorization: "Bearer not-a-sigv4-header");

        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
        Assert.Equal(StsErrorCodes.IncompleteSignature, ErrorCodeOf(response));
    }

    [Fact]
    public async Task UnknownAccessKey_Returns403InvalidClientTokenId()
    {
        var response = await SendAsync(
            "Action=AssumeRole&RoleSessionName=deploy",
            accessKey: "AKIAUNKNOWNKEY000000",
            secret: ParentSecret);

        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
        Assert.Equal(StsErrorCodes.InvalidClientTokenId, ErrorCodeOf(response));
    }

    [Fact]
    public async Task DisabledAccessKey_Returns403AccessDenied()
    {
        const string disabledKey = "AKIADISABLEDKEY00000";
        await _store.PutAccessKeyAsync(
            new AccessKeyRecord(
                disabledKey,
                "disabled-secret",
                AccessKeyStatus.Disabled,
                IsRoot: false,
                "disabled",
                Timestamp.ToUnixTimeMilliseconds(),
                ExpiresAtMs: null));

        var response = await SendAsync(
            "Action=AssumeRole&RoleSessionName=deploy",
            accessKey: disabledKey,
            secret: "disabled-secret");

        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
        Assert.Equal(StsErrorCodes.AccessDenied, ErrorCodeOf(response));
    }

    [Fact]
    public async Task WrongSecret_Returns403SignatureDoesNotMatch()
    {
        var response = await SendAsync(
            "Action=AssumeRole&RoleSessionName=deploy",
            secret: "not-the-parent-secret");

        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
        Assert.Equal(StsErrorCodes.SignatureDoesNotMatch, ErrorCodeOf(response));
    }

    [Fact]
    public async Task MissingRoleSessionName_Returns400ValidationError()
    {
        var response = await SendAsync("Action=AssumeRole&DurationSeconds=3600");

        Assert.Equal(StatusCodes.Status400BadRequest, response.Status);
        Assert.Equal(StsErrorCodes.ValidationError, ErrorCodeOf(response));
    }

    [Fact]
    public async Task GetCallerIdentity_ReturnsTheSigningKey()
    {
        var response = await SendAsync("Action=GetCallerIdentity&Version=2011-06-15");

        Assert.Equal(StatusCodes.Status200OK, response.Status);

        var result = XDocument.Parse(response.Body)
            .Root!
            .Element(StsXml.Namespace + "GetCallerIdentityResult")!;

        Assert.Equal(
            $"arn:aws:iam::{StsXml.AccountId}:user/{ParentAccessKeyId}",
            result.Element(StsXml.Namespace + "Arn")!.Value);
        Assert.Equal(ParentAccessKeyId, result.Element(StsXml.Namespace + "UserId")!.Value);
        Assert.Equal(StsXml.AccountId, result.Element(StsXml.Namespace + "Account")!.Value);
    }

    [Fact]
    public async Task GetCallerIdentity_WithTemporaryCredentials_AnswersInsteadOfRefusing()
    {
        const string sessionAccessKeyId = "ASIATEMPSESSION00001";
        const string sessionSecret = "temporary-session-secret";
        const string sessionToken = "temp-token";

        await _store.CreateStsSessionAsync(
            new StsSessionRecord(
                sessionToken,
                sessionAccessKeyId,
                sessionSecret,
                ParentAccessKeyId,
                Timestamp.ToUnixTimeMilliseconds(),
                Timestamp.AddHours(1).ToUnixTimeMilliseconds(),
                PolicyJson: null));

        var response = await SendAsync(
            "Action=GetCallerIdentity",
            accessKey: sessionAccessKeyId,
            secret: sessionSecret,
            securityToken: sessionToken);

        Assert.Equal(StatusCodes.Status200OK, response.Status);

        var result = XDocument.Parse(response.Body)
            .Root!
            .Element(StsXml.Namespace + "GetCallerIdentityResult")!;

        Assert.Equal(
            $"arn:aws:sts::{StsXml.AccountId}:assumed-role/{ParentAccessKeyId}/{sessionAccessKeyId}",
            result.Element(StsXml.Namespace + "Arn")!.Value);
        Assert.Equal(sessionAccessKeyId, result.Element(StsXml.Namespace + "UserId")!.Value);
    }

    [Fact]
    public async Task GetCallerIdentity_WithExpiredSession_Returns403ExpiredToken()
    {
        const string sessionAccessKeyId = "ASIATEMPSESSION00002";
        const string sessionSecret = "expired-session-secret";
        const string sessionToken = "expired-token";

        await _store.CreateStsSessionAsync(
            new StsSessionRecord(
                sessionToken,
                sessionAccessKeyId,
                sessionSecret,
                ParentAccessKeyId,
                Timestamp.AddHours(-2).ToUnixTimeMilliseconds(),
                Timestamp.AddHours(-1).ToUnixTimeMilliseconds(),
                PolicyJson: null));

        var response = await SendAsync(
            "Action=GetCallerIdentity",
            accessKey: sessionAccessKeyId,
            secret: sessionSecret,
            securityToken: sessionToken);

        Assert.Equal(StatusCodes.Status403Forbidden, response.Status);
        Assert.Equal(StsErrorCodes.ExpiredToken, ErrorCodeOf(response));
    }

    private async Task<StsResponse> SendAsync(
        string body,
        string accessKey = ParentAccessKeyId,
        string secret = ParentSecret,
        bool signed = true,
        string? authorization = null,
        string? securityToken = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_store);
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(Timestamp));
        services.AddS3Sharp();

        await using var provider = services.BuildServiceProvider();

        var app = new EndpointApplicationBuilder(provider);
        app.UseS3Sharp();
        var pipeline = app.Build();

        var bytes = Encoding.UTF8.GetBytes(body);
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Method = "POST";
        context.Request.Scheme = "http";
        context.Request.Host = new HostString(HostName);
        context.Request.Path = "/sts";
        context.Request.ContentType = FormContentType;
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        context.Response.Body = new MemoryStream();

        if (authorization is not null)
        {
            context.Request.Headers.Authorization = authorization;
        }
        else if (signed)
        {
            var payloadHash = SigV4CanonicalRequest.ComputeSha256Hex(bytes);
            context.Request.Headers["x-amz-content-sha256"] = payloadHash;
            context.Request.Headers["x-amz-date"] = AmzDate;
            if (securityToken is not null)
            {
                context.Request.Headers["x-amz-security-token"] = securityToken;
            }

            context.Request.Headers.Authorization = Sign(payloadHash, accessKey, secret, securityToken);
        }

        await pipeline(context);

        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return new StsResponse(
            context.Response.StatusCode,
            context.Response.ContentType ?? string.Empty,
            await reader.ReadToEndAsync());
    }

    /// <summary>Signs the request exactly the way the endpoint rebuilds it.</summary>
    private static string Sign(
        string payloadHash,
        string accessKey,
        string secret,
        string? securityToken = null)
    {
        var headers = new List<KeyValuePair<string, string>>
        {
            new("Host", HostName),
            new("Content-Type", FormContentType),
            new("x-amz-content-sha256", payloadHash),
            new("x-amz-date", AmzDate),
        };

        var signedHeaders = SignedHeaderNames.ToList();
        if (securityToken is not null)
        {
            headers.Add(new("x-amz-security-token", securityToken));
            signedHeaders.Add("x-amz-security-token");
        }

        var request = new SigV4Request("POST", "/sts", headers: headers);
        var canonical = SigV4CanonicalRequest.Build(request, signedHeaders, payloadHash);
        var scope = new SigV4CredentialScope(accessKey, DateStamp, Region, "sts");
        var stringToSign = SigV4SigningKey.BuildStringToSign(AmzDate, scope, canonical);
        var signature = SigV4SigningKey.ComputeSignature(
            SigV4SigningKey.Derive(secret, DateStamp, Region, "sts"),
            stringToSign);

        return $"AWS4-HMAC-SHA256 Credential={accessKey}/{DateStamp}/{Region}/sts/aws4_request, "
            + $"SignedHeaders={string.Join(';', signedHeaders)}, Signature={signature}";
    }

    private static XElement CredentialsOf(StsResponse response)
        => XDocument.Parse(response.Body)
            .Root!
            .Element(StsXml.Namespace + "AssumeRoleResult")!
            .Element(StsXml.Namespace + "Credentials")!;

    private static string ErrorCodeOf(StsResponse response)
        => XDocument.Parse(response.Body)
            .Root!
            .Element(StsXml.Namespace + "Error")!
            .Element(StsXml.Namespace + "Code")!
            .Value;

    private sealed record StsResponse(int Status, string ContentType, string Body);

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now)
        {
            _now = now;
        }

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
