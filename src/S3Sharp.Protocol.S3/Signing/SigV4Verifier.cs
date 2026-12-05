using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace S3Sharp.Protocol.S3.Signing;

/// <summary>
/// Verifies SigV4 signatures on header-signed requests and presigned URLs.
/// </summary>
public static class SigV4Verifier
{
    private const string PayloadHeader = "x-amz-content-sha256";
    private const string AmzDateHeader = "x-amz-date";
    private const string DateHeader = "date";
    private const string HostHeader = "host";

    /// <summary>
    /// Verifies an <c>Authorization: AWS4-HMAC-SHA256 ...</c> header.
    /// </summary>
    /// <param name="request">The request the signature covers.</param>
    /// <param name="authorization">The parsed <c>Authorization</c> header.</param>
    /// <param name="secretAccessKey">The secret resolved from the credential's access key id.</param>
    /// <param name="options">Acceptance policy.</param>
    /// <param name="expectedPayloadHash">
    /// The lowercase hex SHA-256 of the received body when the caller already has it.
    /// Used to check the <c>x-amz-content-sha256</c> header, and as the payload hash
    /// when the header is absent.
    /// </param>
    /// <param name="now">The current time; defaults to UTC now.</param>
    public static SigV4VerificationResult VerifyHeader(
        SigV4Request request,
        SigV4AuthorizationHeader authorization,
        string secretAccessKey,
        SigV4VerificationOptions? options = null,
        string? expectedPayloadHash = null,
        DateTimeOffset? now = null)
    {
        options ??= new SigV4VerificationOptions();
        var nowUtc = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();

        var scopeResult = ValidateScope(authorization.Scope, options);
        if (!scopeResult.IsValid)
        {
            return scopeResult;
        }

        if (!Contains(authorization.SignedHeaders, HostHeader))
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.MissingSignedHeader,
                "The host header must be signed.");
        }

        if (!TryFindMissingHeader(request, authorization.SignedHeaders, out var missing))
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.MissingSignedHeader,
                $"Signed header '{missing}' is missing from the request.");
        }

        var amzDate = request.GetHeader(AmzDateHeader);
        DateTimeOffset timestamp;

        if (!string.IsNullOrEmpty(amzDate))
        {
            if (!SigV4Timestamp.TryParse(amzDate, out timestamp))
            {
                return SigV4VerificationResult.Fail(
                    SigV4Failure.TimestampMalformed,
                    "The x-amz-date header is not in ISO 8601 basic format.");
            }

            if (!Contains(authorization.SignedHeaders, AmzDateHeader))
            {
                return SigV4VerificationResult.Fail(
                    SigV4Failure.MissingSignedHeader,
                    "The x-amz-date header must be signed.");
            }
        }
        else
        {
            var date = request.GetHeader(DateHeader);
            if (date is null)
            {
                return SigV4VerificationResult.Fail(
                    SigV4Failure.TimestampMissing,
                    "The request has neither an x-amz-date nor a Date header.");
            }

            if (!DateTimeOffset.TryParse(
                    date,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out timestamp))
            {
                return SigV4VerificationResult.Fail(
                    SigV4Failure.TimestampMalformed,
                    "The Date header is not a valid HTTP date.");
            }

            if (!Contains(authorization.SignedHeaders, DateHeader))
            {
                return SigV4VerificationResult.Fail(
                    SigV4Failure.MissingSignedHeader,
                    "The Date header must be signed when it supplies the timestamp.");
            }
        }

        timestamp = timestamp.ToUniversalTime();
        if (timestamp - nowUtc > options.MaxClockSkew || nowUtc - timestamp > options.MaxClockSkew)
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.ClockSkew,
                "The request timestamp is outside the allowed clock skew.");
        }

        if (!string.Equals(
                authorization.Scope.Date,
                timestamp.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                StringComparison.Ordinal))
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.ScopeMismatch,
                "The credential date does not match the request timestamp.");
        }

        var headerPayload = request.GetHeader(PayloadHeader);
        string payloadHash;

        if (!string.IsNullOrEmpty(headerPayload))
        {
            if (!Contains(authorization.SignedHeaders, PayloadHeader))
            {
                return SigV4VerificationResult.Fail(
                    SigV4Failure.MissingSignedHeader,
                    "The x-amz-content-sha256 header must be signed.");
            }

            payloadHash = headerPayload;

            if (expectedPayloadHash is not null
                && !IsPayloadLiteral(payloadHash)
                && !string.Equals(payloadHash, expectedPayloadHash, StringComparison.OrdinalIgnoreCase))
            {
                return SigV4VerificationResult.Fail(
                    SigV4Failure.PayloadHashMismatch,
                    "The declared payload hash does not match the body.");
            }
        }
        else if (!string.IsNullOrEmpty(expectedPayloadHash))
        {
            payloadHash = expectedPayloadHash;
        }
        else
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.MissingPayloadHash,
                "The request declares no payload hash.");
        }

        string canonicalRequest;
        try
        {
            canonicalRequest = SigV4CanonicalRequest.Build(
                request,
                authorization.SignedHeaders,
                payloadHash);
        }
        catch (InvalidOperationException exception)
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.MissingSignedHeader,
                exception.Message);
        }

        var stringToSign = SigV4SigningKey.BuildStringToSign(
            SigV4Timestamp.FormatValue(timestamp),
            authorization.Scope,
            canonicalRequest);

        var signingKey = SigV4SigningKey.Derive(
            secretAccessKey,
            authorization.Scope.Date,
            authorization.Scope.Region,
            authorization.Scope.Service);

        var expectedSignature = SigV4SigningKey.ComputeSignature(signingKey, stringToSign);

        return FixedTimeEquals(expectedSignature, authorization.Signature)
            ? SigV4VerificationResult.Success
            : SigV4VerificationResult.Fail(
                SigV4Failure.SignatureMismatch,
                "The request signature does not match.");
    }

    /// <summary>Verifies the query-parameter signature of a presigned URL.</summary>
    public static SigV4VerificationResult VerifyPresigned(
        SigV4Request request,
        SigV4PresignedRequest presigned,
        string secretAccessKey,
        SigV4VerificationOptions? options = null,
        DateTimeOffset? now = null)
    {
        options ??= new SigV4VerificationOptions();
        var nowUtc = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();

        var scopeResult = ValidateScope(presigned.Scope, options);
        if (!scopeResult.IsValid)
        {
            return scopeResult;
        }

        if (presigned.ExpiresInSeconds <= 0
            || presigned.ExpiresInSeconds > options.MaxPresignLifetime.TotalSeconds)
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.InvalidExpiry,
                "The presigned URL lifetime is outside the allowed range.");
        }

        if (!Contains(presigned.SignedHeaders, HostHeader))
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.MissingSignedHeader,
                "The host header must be signed.");
        }

        if (!TryFindMissingHeader(request, presigned.SignedHeaders, out var missing))
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.MissingSignedHeader,
                $"Signed header '{missing}' is missing from the request.");
        }

        var timestamp = presigned.Timestamp.ToUniversalTime();
        if (timestamp - nowUtc > options.MaxClockSkew)
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.ClockSkew,
                "The presigned URL is dated too far in the future.");
        }

        if (nowUtc > timestamp.AddSeconds(presigned.ExpiresInSeconds))
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.PresignExpired,
                "The presigned URL has expired.");
        }

        string canonicalRequest;
        try
        {
            canonicalRequest = SigV4CanonicalRequest.Build(
                request,
                presigned.SignedHeaders,
                presigned.PayloadHash,
                isPresigned: true);
        }
        catch (InvalidOperationException exception)
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.MissingSignedHeader,
                exception.Message);
        }

        var stringToSign = SigV4SigningKey.BuildStringToSign(
            SigV4Timestamp.FormatValue(timestamp),
            presigned.Scope,
            canonicalRequest);

        var signingKey = SigV4SigningKey.Derive(
            secretAccessKey,
            presigned.Scope.Date,
            presigned.Scope.Region,
            presigned.Scope.Service);

        var expectedSignature = SigV4SigningKey.ComputeSignature(signingKey, stringToSign);

        return FixedTimeEquals(expectedSignature, presigned.Signature)
            ? SigV4VerificationResult.Success
            : SigV4VerificationResult.Fail(
                SigV4Failure.SignatureMismatch,
                "The presigned URL signature does not match.");
    }

    private static SigV4VerificationResult ValidateScope(
        SigV4CredentialScope scope,
        SigV4VerificationOptions options)
    {
        if (!string.Equals(scope.Service, options.ExpectedService, StringComparison.Ordinal))
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.ScopeMismatch,
                $"The credential is scoped to service '{scope.Service}'.");
        }

        if (options.ExpectedRegion is not null
            && !string.Equals(scope.Region, options.ExpectedRegion, StringComparison.Ordinal))
        {
            return SigV4VerificationResult.Fail(
                SigV4Failure.ScopeMismatch,
                $"The credential is scoped to region '{scope.Region}'.");
        }

        return SigV4VerificationResult.Success;
    }

    private static bool TryFindMissingHeader(
        SigV4Request request,
        IReadOnlyList<string> signedHeaders,
        out string? missing)
    {
        foreach (var name in signedHeaders)
        {
            if (request.GetHeaderValues(name).Count == 0)
            {
                missing = name;
                return false;
            }
        }

        missing = null;
        return true;
    }

    private static bool Contains(IReadOnlyList<string> values, string value)
    {
        foreach (var current in values)
        {
            if (string.Equals(current, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPayloadLiteral(string value)
        => value.Equals(SigV4PresignedRequest.UnsignedPayload, StringComparison.Ordinal)
            || value.StartsWith("STREAMING-", StringComparison.Ordinal);

    private static bool FixedTimeEquals(string expected, string actual)
    {
        if (expected.Length != actual.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(actual));
    }
}
