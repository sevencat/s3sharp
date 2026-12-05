using System.Globalization;
using System.Xml.Linq;

namespace S3Sharp.Protocol.S3.Sts;

/// <summary>Writes the STS XML documents the server returns.</summary>
public static class StsXml
{
    /// <summary>The STS namespace (<c>https://sts.amazonaws.com/doc/2011-06-15/</c>).</summary>
    public static readonly XNamespace Namespace = "https://sts.amazonaws.com/doc/2011-06-15/";

    private const string Declaration = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>";
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";
    /// <summary>
    /// The single account every identity belongs to. S3Sharp is one tenant, so
    /// STS answers with a fixed account id instead of inventing numbers.
    /// </summary>
    public const string AccountId = "000000000000";

    public static string AssumeRole(string roleSessionName, StsCredentials credentials, string requestId)
    {
        ArgumentNullException.ThrowIfNull(roleSessionName);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(requestId);

        var root = new XElement(
            Namespace + "AssumeRoleResponse",
            new XElement(
                Namespace + "AssumeRoleResult",
                Credentials(credentials),
                new XElement(
                    Namespace + "AssumedRoleUser",
                    new XElement(
                        Namespace + "Arn",
                        $"arn:aws:sts::{AccountId}:assumed-role/{roleSessionName}"),
                    new XElement(
                        Namespace + "AssumedRoleId",
                        $"{roleSessionName}:{roleSessionName}"))),
            ResponseMetadata(requestId));

        return Serialize(root);
    }

    public static string GetSessionToken(StsCredentials credentials, string requestId)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(requestId);

        var root = new XElement(
            Namespace + "GetSessionTokenResponse",
            new XElement(
                Namespace + "GetSessionTokenResult",
                Credentials(credentials)),
            ResponseMetadata(requestId));

        return Serialize(root);
    }

    /// <summary>
    /// Answers <c>GetCallerIdentity</c>; <paramref name="arn"/> and
    /// <paramref name="userId"/> describe the identity that signed the request.
    /// </summary>
    public static string GetCallerIdentity(string arn, string userId, string requestId)
    {
        ArgumentNullException.ThrowIfNull(arn);
        ArgumentNullException.ThrowIfNull(userId);
        ArgumentNullException.ThrowIfNull(requestId);

        var root = new XElement(
            Namespace + "GetCallerIdentityResponse",
            new XElement(
                Namespace + "GetCallerIdentityResult",
                new XElement(Namespace + "Arn", arn),
                new XElement(Namespace + "UserId", userId),
                new XElement(Namespace + "Account", AccountId)),
            ResponseMetadata(requestId));

        return Serialize(root);
    }

    public static string Error(StsError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var root = new XElement(
            Namespace + "ErrorResponse",
            new XElement(
                Namespace + "Error",
                new XElement(Namespace + "Type", "Sender"),
                new XElement(Namespace + "Code", error.Code),
                new XElement(Namespace + "Message", error.Message)));

        if (error.RequestId is not null)
        {
            root.Add(new XElement(Namespace + "RequestId", error.RequestId));
        }

        return Serialize(root);
    }

    /// <summary>Formats an expiration the way STS renders <c>Expiration</c>.</summary>
    public static string FormatTimestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString(TimestampFormat, CultureInfo.InvariantCulture);

    private static XElement Credentials(StsCredentials credentials) =>
        new(
            Namespace + "Credentials",
            new XElement(Namespace + "AccessKeyId", credentials.AccessKeyId),
            new XElement(Namespace + "SecretAccessKey", credentials.SecretAccessKey),
            new XElement(Namespace + "SessionToken", credentials.SessionToken),
            new XElement(Namespace + "Expiration", FormatTimestamp(credentials.Expiration)));

    private static XElement ResponseMetadata(string requestId) =>
        new(
            Namespace + "ResponseMetadata",
            new XElement(Namespace + "RequestId", requestId));

    private static string Serialize(XElement root)
        => Declaration + "\n" + root.ToString(SaveOptions.DisableFormatting);
}
