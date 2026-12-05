using S3Sharp.Protocol.S3.Auth;
using S3Sharp.Protocol.S3.Serialization;
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Protocol.S3.Streaming;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Resolves the identity behind an S3 request and verifies its signature. Every
/// data-plane handler calls this once before touching metadata or disks, so the
/// rules for static keys, temporary sessions, expiry and revocation live in one
/// place.
/// </summary>
/// <remarks>
/// A request signed with <c>x-amz-security-token</c> (or the presigned
/// <c>X-Amz-Security-Token</c> query parameter) is authenticated as the session:
/// the token must exist, be unexpired, and name the same access key as the
/// credential scope. The session is only as alive as its parent key, so a
/// disabled or expired parent revokes it immediately. Without a token the access
/// key id must exist, be enabled, and be unexpired. Only then is the secret used
/// to check the SigV4 signature, scoped to the <c>s3</c> service.
/// A request with neither an <c>Authorization</c> header nor presign parameters
/// succeeds as <see cref="S3Identity.Anonymous"/>; the data plane then decides
/// from the bucket policy whether that caller may read.
/// </remarks>
public sealed class S3RequestAuthenticator
{
    private const string AuthorizationHeader = "authorization";
    private const string SecurityTokenHeader = "x-amz-security-token";
    private const string SecurityTokenQuery = "X-Amz-Security-Token";
    private const string PresignAlgorithmQuery = "X-Amz-Algorithm";
    private const string AmzDateHeader = "x-amz-date";

    private static readonly SigV4VerificationOptions S3Options =
        new() { ExpectedService = "s3" };

    private readonly MetadataStore _store;
    private readonly TimeProvider _time;

    public S3RequestAuthenticator(MetadataStore store, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(time);

        _store = store;
        _time = time;
    }

    /// <summary>
    /// Authenticates a header-signed or presigned request.
    /// </summary>
    /// <param name="request">The transport-neutral request.</param>
    /// <param name="expectedPayloadHash">
    /// The lowercase hex SHA-256 of the body when the caller already read it; the
    /// verifier then checks the declared <c>x-amz-content-sha256</c> against it.
    /// Pass <see langword="null"/> for streaming uploads, where only the signed
    /// header value is available up front.
    /// </param>
    /// <param name="cancellationToken">Cancels metadata reads.</param>
    public async Task<S3AuthenticationResult> AuthenticateAsync(
        SigV4Request request,
        string? expectedPayloadHash = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var authorization = request.GetHeader(AuthorizationHeader);
        SigV4AuthorizationHeader? header = null;
        SigV4PresignedRequest? presigned = null;
        string? sessionToken;

        if (!string.IsNullOrEmpty(authorization))
        {
            if (!SigV4AuthorizationHeader.TryParse(authorization, out header) || header is null)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.AuthorizationHeaderMalformed,
                    "The Authorization header is malformed.");
            }

            sessionToken = request.GetHeader(SecurityTokenHeader);
        }
        else if (request.GetQuery(PresignAlgorithmQuery) is not null)
        {
            if (!SigV4PresignedRequest.TryParse(request.Query, out presigned) || presigned is null)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.AuthorizationQueryParametersError,
                    "The presigned URL parameters are malformed.");
            }

            sessionToken = request.GetQuery(SecurityTokenQuery);
        }
        else
        {
            // No signature material at all: the caller is anonymous. A security
            // token without a signature is a broken signed request rather than an
            // anonymous one, so it keeps failing instead of being downgraded.
            if (request.GetHeader(SecurityTokenHeader) is not null
                || request.GetQuery(SecurityTokenQuery) is not null)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.AccessDenied,
                    "The request is missing a signature.");
            }

            return S3AuthenticationResult.Success(S3Identity.Anonymous);
        }

        var scope = header is not null ? header.Scope : presigned!.Scope;
        var now = _time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();

        S3Identity identity;
        string secretAccessKey;

        if (sessionToken is not null)
        {
            var session = await _store.FindStsSessionAsync(sessionToken, cancellationToken);
            if (session is null)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.InvalidToken,
                    "The security token is not recognized.");
            }

            if (session.ExpiresAtMs <= nowMs)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.ExpiredToken,
                    "The security token has expired.");
            }

            if (!string.Equals(session.AccessKeyId, scope.AccessKeyId, StringComparison.Ordinal))
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.InvalidToken,
                    "The security token was issued for a different access key.");
            }

            var parent = await _store.FindAccessKeyAsync(session.ParentAccessKeyId, cancellationToken);
            if (parent is null)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.AccessDenied,
                    "The access key that issued the session no longer exists.");
            }

            if (parent.Status != AccessKeyStatus.Enabled)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.AccessDenied,
                    "The access key that issued the session is disabled.");
            }

            if (parent.ExpiresAtMs is { } parentExpiry && parentExpiry <= nowMs)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.AccessDenied,
                    "The access key that issued the session has expired.");
            }

            secretAccessKey = session.SecretAccessKey;
            identity = new S3Identity(
                session.AccessKeyId,
                IsRoot: false,
                session.ParentAccessKeyId,
                session.PolicyJson);
        }
        else
        {
            var key = await _store.FindAccessKeyAsync(scope.AccessKeyId, cancellationToken);
            if (key is null)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.InvalidAccessKeyId,
                    "The access key id does not exist.");
            }

            if (key.Status != AccessKeyStatus.Enabled)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.AccessDenied,
                    "The access key is disabled.");
            }

            if (key.ExpiresAtMs is { } keyExpiry && keyExpiry <= nowMs)
            {
                return S3AuthenticationResult.Fail(
                    S3ErrorCodes.AccessDenied,
                    "The access key has expired.");
            }

            secretAccessKey = key.SecretAccessKey;
            identity = new S3Identity(key.AccessKeyId, key.IsRoot);
        }

        var verification = presigned is not null
            ? SigV4Verifier.VerifyPresigned(request, presigned, secretAccessKey, S3Options, now)
            : SigV4Verifier.VerifyHeader(request, header!, secretAccessKey, S3Options, expectedPayloadHash, now);

        if (!verification.IsValid)
        {
            return MapFailure(verification);
        }

        // A header-signed request carries the seed signature and the signing key that an
        // aws-chunked body continues from. Presigned requests never carry a chunked body,
        // because the payload hash is part of the query signature instead.
        if (header is not null && request.GetHeader(AmzDateHeader) is { Length: > 0 } timestamp)
        {
            return S3AuthenticationResult.Success(
                identity,
                AwsChunkedSignature.Create(timestamp, header.Scope, header.Signature, secretAccessKey));
        }

        return S3AuthenticationResult.Success(identity);
    }

    /// <summary>
    /// Maps a verification failure onto the S3 error AWS clients expect. The
    /// credential failures above already map themselves; these are the signature
    /// and timestamp problems.
    /// </summary>
    private static S3AuthenticationResult MapFailure(SigV4VerificationResult result)
        => result.Failure switch
        {
            SigV4Failure.SignatureMismatch or SigV4Failure.PayloadHashMismatch
                => S3AuthenticationResult.Fail(S3ErrorCodes.SignatureDoesNotMatch, result.Message),
            SigV4Failure.ClockSkew
                => S3AuthenticationResult.Fail(S3ErrorCodes.RequestTimeTooSkewed, result.Message),
            SigV4Failure.ScopeMismatch
                or SigV4Failure.MissingSignedHeader
                or SigV4Failure.MalformedAuthorization
                => S3AuthenticationResult.Fail(S3ErrorCodes.AuthorizationHeaderMalformed, result.Message),
            _ => S3AuthenticationResult.Fail(S3ErrorCodes.AccessDenied, result.Message),
        };
}
