using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using S3Sharp.Protocol.S3.Policies;
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Protocol.S3.Sts;
using S3Sharp.Storage.Metadata;

namespace S3Sharp.Hosting;

/// <summary>
/// Serves the STS Query API. Reads query plus form, verifies the SigV4
/// signature against the parent static access key, then mints a session
/// credential and persists it before answering.
/// </summary>
/// <remarks>
/// The parent identity is always the static access key that signed the
/// request; <c>RoleArn</c> is accepted for client-compatibility but ignored,
/// which is the MinIO/DJI-compatible semantic. <c>GetSessionToken</c> issues an
/// unscoped session for that key, while a request already signed with temporary
/// credentials is refused because a session may not chain another. A missing
/// <see cref="MetadataStore"/> in DI answers <c>InternalFailure</c> instead of
/// throwing, so an embedder sees a protocol error rather than a dropped
/// connection.
/// </remarks>
internal sealed class StsEndpoint
{
    private const int MaxRequestBodyBytes = 64 * 1024;
    private const int MaxSessionTokenAttempts = 3;
    private const string FormContentType = "application/x-www-form-urlencoded";
    private const string SecurityTokenHeader = "x-amz-security-token";

    private readonly TimeProvider _time;

    public StsEndpoint(TimeProvider time)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    public async Task HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var cancellationToken = context.RequestAborted;
        var requestId = Guid.NewGuid().ToString();

        var rawAuthorization = context.Request.Headers.Authorization.ToString();
        if (!SigV4AuthorizationHeader.TryParse(rawAuthorization, out var authorization)
            || authorization is null)
        {
            var code = string.IsNullOrEmpty(rawAuthorization)
                ? StsErrorCodes.MissingAuthenticationToken
                : StsErrorCodes.IncompleteSignature;
            await WriteErrorAsync(
                context,
                new StsError(code, "The request must carry a SigV4 Authorization header.", requestId),
                cancellationToken);
            return;
        }

        var store = context.RequestServices.GetService<MetadataStore>();
        if (store is null)
        {
            await WriteErrorAsync(
                context,
                new StsError(
                    StsErrorCodes.InternalFailure,
                    "The STS endpoint has no metadata store registered.",
                    requestId),
                cancellationToken);
            return;
        }

        var now = _time.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();

        var body = await TryReadBodyAsync(context.Request, cancellationToken);
        if (body is null)
        {
            await WriteErrorAsync(
                context,
                new StsError(StsErrorCodes.ValidationError, "The request body is too large.", requestId),
                cancellationToken);
            return;
        }

        var payloadHash = SigV4CanonicalRequest.ComputeSha256Hex(body);
        var securityToken = context.Request.Headers[SecurityTokenHeader].ToString();
        if (!string.IsNullOrEmpty(securityToken))
        {
            await HandleTemporaryCredentialsAsync(
                context,
                store,
                authorization,
                securityToken,
                body,
                payloadHash,
                now,
                nowMs,
                requestId,
                cancellationToken);
            return;
        }

        var parent = await store.FindAccessKeyAsync(authorization.Scope.AccessKeyId, cancellationToken);
        if (parent is null)
        {
            await WriteErrorAsync(
                context,
                new StsError(
                    StsErrorCodes.InvalidClientTokenId,
                    "The security token included in the request is invalid.",
                    requestId),
                cancellationToken);
            return;
        }

        if (parent.Status != AccessKeyStatus.Enabled
            || (parent.ExpiresAtMs is { } expiresAtMs && expiresAtMs <= nowMs))
        {
            await WriteErrorAsync(
                context,
                new StsError(
                    StsErrorCodes.AccessDenied,
                    "The parent access key is disabled or expired.",
                    requestId),
                cancellationToken);
            return;
        }

        var verification = SigV4Verifier.VerifyHeader(
            context.Request.ToSigV4Request(),
            authorization,
            parent.SecretAccessKey,
            new SigV4VerificationOptions { ExpectedService = "sts" },
            payloadHash,
            now);

        if (!verification.IsValid)
        {
            await WriteErrorAsync(context, MapFailure(verification, requestId), cancellationToken);
            return;
        }

        if (!StsRequestParser.TryParse(CollectParameters(context.Request, body), out var request, out var parseError))
        {
            await WriteErrorAsync(context, parseError! with { RequestId = requestId }, cancellationToken);
            return;
        }

        if (request!.Action == StsAction.GetCallerIdentity)
        {
            // Answering the caller's own identity needs no session, so it is
            // served before any policy or duration handling.
            await WriteCallerIdentityAsync(
                context,
                parent.AccessKeyId,
                $"arn:aws:iam::{StsXml.AccountId}:user/{parent.AccessKeyId}",
                requestId,
                cancellationToken);
            return;
        }

        if (request.Action == StsAction.AssumeRole)
        {
            if (request.Policy is not null
                && !S3Policy.TryParse(request.Policy, out _, out var policyError))
            {
                await WriteErrorAsync(
                    context,
                    new StsError(StsErrorCodes.MalformedPolicyDocument, policyError!, requestId),
                    cancellationToken);
                return;
            }

            // A session policy is the only thing that bounds a credential minted
            // by the root key, which is itself unrestricted; without one the
            // session would be root in all but name. GetSessionToken is the
            // deliberate exception: it exists precisely to hand out an
            // unscoped session for the caller's own identity.
            if (parent.IsRoot && request.Policy is null)
            {
                await WriteErrorAsync(
                    context,
                    new StsError(
                        StsErrorCodes.AccessDenied,
                        "A session policy is required when the request is signed by the root access key.",
                        requestId),
                    cancellationToken);
                return;
            }
        }

        await IssueSessionAsync(context, store, parent, request, now, requestId, cancellationToken);
    }

    /// <summary>
    /// Resolves a request signed with temporary credentials and verifies its
    /// signature against the session secret. Only <c>GetCallerIdentity</c> is
    /// answered: both actions that mint a session are rooted in a static key, so
    /// a temporary credential may not chain another one.
    /// </summary>
    private static async Task HandleTemporaryCredentialsAsync(
        HttpContext context,
        MetadataStore store,
        SigV4AuthorizationHeader authorization,
        string securityToken,
        byte[] body,
        string payloadHash,
        DateTimeOffset now,
        long nowMs,
        string requestId,
        CancellationToken cancellationToken)
    {
        var session = await store.FindStsSessionAsync(securityToken, cancellationToken);
        if (session is null
            || !string.Equals(session.AccessKeyId, authorization.Scope.AccessKeyId, StringComparison.Ordinal))
        {
            await WriteErrorAsync(
                context,
                new StsError(
                    StsErrorCodes.InvalidClientTokenId,
                    "The security token included in the request is invalid.",
                    requestId),
                cancellationToken);
            return;
        }

        if (session.ExpiresAtMs <= nowMs)
        {
            await WriteErrorAsync(
                context,
                new StsError(
                    StsErrorCodes.ExpiredToken,
                    "The security token included in the request is expired.",
                    requestId),
                cancellationToken);
            return;
        }

        var verification = SigV4Verifier.VerifyHeader(
            context.Request.ToSigV4Request(),
            authorization,
            session.SecretAccessKey,
            new SigV4VerificationOptions { ExpectedService = "sts" },
            payloadHash,
            now);

        if (!verification.IsValid)
        {
            await WriteErrorAsync(context, MapFailure(verification, requestId), cancellationToken);
            return;
        }

        if (!StsRequestParser.TryParse(CollectParameters(context.Request, body), out var request, out var parseError))
        {
            await WriteErrorAsync(context, parseError! with { RequestId = requestId }, cancellationToken);
            return;
        }

        if (request!.Action != StsAction.GetCallerIdentity)
        {
            await WriteErrorAsync(
                context,
                new StsError(
                    StsErrorCodes.AccessDenied,
                    "Temporary credentials cannot be used to obtain another session.",
                    requestId),
                cancellationToken);
            return;
        }

        await WriteCallerIdentityAsync(
            context,
            session.AccessKeyId,
            $"arn:aws:sts::{StsXml.AccountId}:assumed-role/{session.ParentAccessKeyId}/{session.AccessKeyId}",
            requestId,
            cancellationToken);
    }

    private static Task WriteCallerIdentityAsync(
        HttpContext context,
        string userId,
        string arn,
        string requestId,
        CancellationToken cancellationToken)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/xml; charset=utf-8";
        return context.Response.WriteAsync(
            StsXml.GetCallerIdentity(arn, userId, requestId),
            cancellationToken);
    }

    private static async Task IssueSessionAsync(
        HttpContext context,
        MetadataStore store,
        AccessKeyRecord parent,
        StsRequest request,
        DateTimeOffset now,
        string requestId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var credentials = StsCredentialFactory.Create(now, request.DurationSeconds);
            var session = new StsSessionRecord(
                credentials.SessionToken,
                credentials.AccessKeyId,
                credentials.SecretAccessKey,
                parent.AccessKeyId,
                now.ToUnixTimeMilliseconds(),
                credentials.Expiration.ToUnixTimeMilliseconds(),
                request.Policy);

            try
            {
                await store.CreateStsSessionAsync(session, cancellationToken);
            }
            catch (MetadataConflictException) when (attempt < MaxSessionTokenAttempts)
            {
                // A token collision is astronomically unlikely; retry with a fresh set.
                continue;
            }
            catch (MetadataConflictException)
            {
                await WriteErrorAsync(
                    context,
                    new StsError(
                        StsErrorCodes.InternalFailure,
                        "Could not allocate a unique session token.",
                        requestId),
                    cancellationToken);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/xml; charset=utf-8";
            await context.Response.WriteAsync(
                request.Action == StsAction.AssumeRole
                    ? StsXml.AssumeRole(request.RoleSessionName, credentials, requestId)
                    : StsXml.GetSessionToken(credentials, requestId),
                cancellationToken);
            return;
        }
    }

    /// <summary>
    /// Reads the body so its hash can be checked against
    /// <c>x-amz-content-sha256</c>. Returns <see langword="null"/> when the body
    /// exceeds <see cref="MaxRequestBodyBytes"/>; an empty body is an empty array.
    /// </summary>
    private static async Task<byte[]?> TryReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxRequestBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];

        while (true)
        {
            var read = await request.Body.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > MaxRequestBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static Dictionary<string, string?> CollectParameters(HttpRequest request, byte[] body)
    {
        var pairs = new List<KeyValuePair<string, IEnumerable<string>>>(request.Query.Count + 8);
        foreach (var pair in request.Query)
        {
            pairs.Add(new(pair.Key, pair.Value));
        }

        if (body.Length > 0 && IsFormUrlEncoded(request))
        {
            foreach (var pair in QueryHelpers.ParseQuery(Encoding.UTF8.GetString(body)))
            {
                pairs.Add(new(pair.Key, pair.Value));
            }
        }

        return StsRequestParser.ToParameterMap(pairs);
    }

    private static bool IsFormUrlEncoded(HttpRequest request)
        => request.ContentType is { } contentType
            && contentType.StartsWith(FormContentType, StringComparison.OrdinalIgnoreCase);

    private static StsError MapFailure(SigV4VerificationResult result, string requestId)
    {
        var code = result.Failure switch
        {
            SigV4Failure.MissingAuthorization => StsErrorCodes.MissingAuthenticationToken,
            SigV4Failure.MalformedAuthorization => StsErrorCodes.IncompleteSignature,
            SigV4Failure.SignatureMismatch => StsErrorCodes.SignatureDoesNotMatch,
            _ => StsErrorCodes.IncompleteSignature,
        };

        return new StsError(code, result.Message, requestId);
    }

    private static Task WriteErrorAsync(HttpContext context, StsError error, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = error.StatusCode;
        context.Response.ContentType = "text/xml; charset=utf-8";
        return context.Response.WriteAsync(StsXml.Error(error), cancellationToken);
    }
}
