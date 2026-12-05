namespace S3Sharp.Protocol.S3.Sts;

/// <summary>An STS error document, rendered by <see cref="StsXml.Error"/>.</summary>
public sealed record StsError(string Code, string Message, string? RequestId = null)
{
    public int StatusCode => StsErrorCodes.GetStatusCode(Code);
}

/// <summary>The STS error codes this server emits and their HTTP statuses.</summary>
public static class StsErrorCodes
{
    public const string AccessDenied = "AccessDenied";
    public const string ExpiredToken = "ExpiredToken";
    public const string IncompleteSignature = "IncompleteSignature";
    public const string InternalFailure = "InternalFailure";
    public const string InvalidAction = "InvalidAction";
    public const string InvalidClientTokenId = "InvalidClientTokenId";
    public const string InvalidParameterValue = "InvalidParameterValue";
    public const string InvalidToken = "InvalidToken";
    public const string MalformedPolicyDocument = "MalformedPolicyDocument";
    public const string MissingAction = "MissingAction";
    public const string MissingAuthenticationToken = "MissingAuthenticationToken";
    public const string SignatureDoesNotMatch = "SignatureDoesNotMatch";
    public const string ValidationError = "ValidationError";

    public static int GetStatusCode(string code)
        => code switch
        {
            AccessDenied
                or ExpiredToken
                or IncompleteSignature
                or InvalidClientTokenId
                or InvalidToken
                or MissingAuthenticationToken
                or SignatureDoesNotMatch => 403,
            InternalFailure => 500,
            _ => 400,
        };
}
