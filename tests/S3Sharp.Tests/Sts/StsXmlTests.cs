using System.Xml.Linq;
using S3Sharp.Protocol.S3.Sts;
using Xunit;

namespace S3Sharp.Tests.Sts;

public sealed class StsXmlTests
{
    private static readonly DateTimeOffset Expiration = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);
    private static readonly StsCredentials Credentials =
        new("ASIAEXAMPLE00000001", "secret", "token-with/base64+chars==", Expiration);
    private static readonly XNamespace Ns = StsXml.Namespace;

    [Fact]
    public void AssumeRole_RendersCredentialsAndAssumedRoleUser()
    {
        var xml = StsXml.AssumeRole("dji-pilot", Credentials, "request-1");
        var root = XDocument.Parse(xml).Root!;

        Assert.Equal("AssumeRoleResponse", root.Name.LocalName);
        Assert.Equal(Ns, root.Name.Namespace);

        var result = root.Element(Ns + "AssumeRoleResult")!;
        var credentials = result.Element(Ns + "Credentials")!;
        Assert.Equal("ASIAEXAMPLE00000001", credentials.Element(Ns + "AccessKeyId")!.Value);
        Assert.Equal("secret", credentials.Element(Ns + "SecretAccessKey")!.Value);
        Assert.Equal("token-with/base64+chars==", credentials.Element(Ns + "SessionToken")!.Value);
        Assert.Equal("2024-01-02T03:04:05Z", credentials.Element(Ns + "Expiration")!.Value);

        var user = result.Element(Ns + "AssumedRoleUser")!;
        Assert.Equal("arn:aws:sts::000000000000:assumed-role/dji-pilot", user.Element(Ns + "Arn")!.Value);
        Assert.Equal("dji-pilot:dji-pilot", user.Element(Ns + "AssumedRoleId")!.Value);

        Assert.Equal("request-1", root.Element(Ns + "ResponseMetadata")!.Element(Ns + "RequestId")!.Value);
    }

    [Fact]
    public void GetSessionToken_RendersCredentials()
    {
        var xml = StsXml.GetSessionToken(Credentials, "request-2");
        var root = XDocument.Parse(xml).Root!;

        Assert.Equal("GetSessionTokenResponse", root.Name.LocalName);
        Assert.Equal(Ns, root.Name.Namespace);

        var credentials = root.Element(Ns + "GetSessionTokenResult")!.Element(Ns + "Credentials")!;
        Assert.Equal("ASIAEXAMPLE00000001", credentials.Element(Ns + "AccessKeyId")!.Value);
        Assert.Equal("2024-01-02T03:04:05Z", credentials.Element(Ns + "Expiration")!.Value);
        Assert.Equal("request-2", root.Element(Ns + "ResponseMetadata")!.Element(Ns + "RequestId")!.Value);
    }

    [Fact]
    public void GetCallerIdentity_RendersArnUserIdAndAccount()
    {
        var xml = StsXml.GetCallerIdentity(
            "arn:aws:iam::000000000000:user/APEXAMPLE",
            "APEXAMPLE",
            "request-4");
        var root = XDocument.Parse(xml).Root!;

        Assert.Equal("GetCallerIdentityResponse", root.Name.LocalName);
        Assert.Equal(Ns, root.Name.Namespace);

        var result = root.Element(Ns + "GetCallerIdentityResult")!;
        Assert.Equal("arn:aws:iam::000000000000:user/APEXAMPLE", result.Element(Ns + "Arn")!.Value);
        Assert.Equal("APEXAMPLE", result.Element(Ns + "UserId")!.Value);
        Assert.Equal("000000000000", result.Element(Ns + "Account")!.Value);
        Assert.Equal("request-4", root.Element(Ns + "ResponseMetadata")!.Element(Ns + "RequestId")!.Value);
    }

    [Fact]
    public void Error_RendersSenderTypeAndRequestId()
    {
        var xml = StsXml.Error(new StsError(StsErrorCodes.MalformedPolicyDocument, "bad policy", "request-3"));
        var root = XDocument.Parse(xml).Root!;

        Assert.Equal("ErrorResponse", root.Name.LocalName);
        Assert.Equal(Ns, root.Name.Namespace);

        var error = root.Element(Ns + "Error")!;
        Assert.Equal("Sender", error.Element(Ns + "Type")!.Value);
        Assert.Equal("MalformedPolicyDocument", error.Element(Ns + "Code")!.Value);
        Assert.Equal("bad policy", error.Element(Ns + "Message")!.Value);
        Assert.Equal("request-3", root.Element(Ns + "RequestId")!.Value);
    }

    [Fact]
    public void Error_OmitsRequestIdWhenNull()
    {
        var xml = StsXml.Error(new StsError("ValidationError", "bad"));
        var root = XDocument.Parse(xml).Root!;

        Assert.Null(root.Element(Ns + "RequestId"));
    }

    [Fact]
    public void Expiration_IsRenderedInUtcWithoutFractionalSeconds()
    {
        Assert.Equal(
            "2024-01-02T03:04:05Z",
            StsXml.FormatTimestamp(Expiration.ToOffset(TimeSpan.FromHours(2))));
    }
}
