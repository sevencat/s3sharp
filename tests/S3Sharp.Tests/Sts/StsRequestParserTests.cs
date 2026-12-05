using S3Sharp.Protocol.S3.Sts;
using Xunit;

namespace S3Sharp.Tests.Sts;

public sealed class StsRequestParserTests
{
    private static Dictionary<string, string?> Params(params (string Key, string? Value)[] values)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            map[key] = value;
        }

        return map;
    }

    [Fact]
    public void AssumeRole_DefaultsDurationTo3600()
    {
        var parsed = StsRequestParser.TryParse(
            Params(("Action", "AssumeRole"), ("RoleSessionName", "dji-pilot")),
            out var request,
            out var error);

        Assert.True(parsed);
        Assert.Null(error);
        Assert.NotNull(request);
        Assert.Equal(StsAction.AssumeRole, request.Action);
        Assert.Equal(3600, request.DurationSeconds);
        Assert.Equal("dji-pilot", request.RoleSessionName);
        Assert.Null(request.Policy);
        Assert.Null(request.RoleArn);
    }

    [Theory]
    [InlineData("900", true)]
    [InlineData("43200", true)]
    [InlineData("899", false)]
    [InlineData("43201", false)]
    [InlineData("abc", false)]
    public void AssumeRole_EnforcesDurationBounds(string duration, bool expected)
    {
        var parsed = StsRequestParser.TryParse(
            Params(
                ("Action", "AssumeRole"),
                ("RoleSessionName", "session"),
                ("DurationSeconds", duration)),
            out var request,
            out var error);

        Assert.Equal(expected, parsed);
        if (expected)
        {
            Assert.Null(error);
            Assert.Equal(int.Parse(duration, System.Globalization.CultureInfo.InvariantCulture), request!.DurationSeconds);
        }
        else
        {
            Assert.Equal(StsErrorCodes.ValidationError, error!.Code);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("3600", true)]
    [InlineData("129600", true)]
    [InlineData("900", true)]
    [InlineData("899", false)]
    [InlineData("129601", false)]
    public void GetSessionToken_DefaultsTo3600AndAllows36Hours(string? duration, bool expected)
    {
        var values = Params(("Action", "GetSessionToken"));
        if (duration is not null)
        {
            values["DurationSeconds"] = duration;
        }

        var parsed = StsRequestParser.TryParse(values, out var request, out var error);

        Assert.Equal(expected, parsed);
        if (expected)
        {
            Assert.Equal(duration is null ? 3600 : int.Parse(duration, System.Globalization.CultureInfo.InvariantCulture), request!.DurationSeconds);
            Assert.Equal(StsAction.GetSessionToken, request.Action);
        }
        else
        {
            Assert.Equal(StsErrorCodes.ValidationError, error!.Code);
        }
    }

    [Fact]
    public void MissingAction_ReturnsMissingAction()
    {
        Assert.False(StsRequestParser.TryParse(Params(), out _, out var error));
        Assert.Equal(StsErrorCodes.MissingAction, error!.Code);
    }

    [Fact]
    public void UnknownAction_ReturnsInvalidAction()
    {
        Assert.False(StsRequestParser.TryParse(Params(("Action", "GetFederationToken")), out _, out var error));
        Assert.Equal(StsErrorCodes.InvalidAction, error!.Code);
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void GetCallerIdentity_NeedsNoSessionParameters()
    {
        Assert.True(StsRequestParser.TryParse(
            Params(("Action", "GetCallerIdentity")),
            out var request,
            out var error));

        Assert.Null(error);
        Assert.Equal(StsAction.GetCallerIdentity, request!.Action);
        Assert.Equal(0, request.DurationSeconds);
        Assert.Equal(string.Empty, request.RoleSessionName);
    }

    [Fact]
    public void GetCallerIdentity_IgnoresDurationBounds()
    {
        Assert.True(StsRequestParser.TryParse(
            Params(("Action", "GetCallerIdentity"), ("DurationSeconds", "1")),
            out var request,
            out _));

        Assert.Equal(0, request!.DurationSeconds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("a")]
    [InlineData("has spaces")]
    [InlineData("has/slash")]
    public void AssumeRole_RejectsBadSessionName(string? sessionName)
    {
        var values = Params(("Action", "AssumeRole"));
        if (sessionName is not null)
        {
            values["RoleSessionName"] = sessionName;
        }

        Assert.False(StsRequestParser.TryParse(values, out _, out var error));
        Assert.Equal(StsErrorCodes.ValidationError, error!.Code);
    }

    [Fact]
    public void AssumeRole_AcceptsSixtyFourCharacterSessionName()
    {
        var name = new string('a', 64);

        Assert.True(StsRequestParser.TryParse(
            Params(("Action", "AssumeRole"), ("RoleSessionName", name)),
            out var request,
            out _));
        Assert.Equal(name, request!.RoleSessionName);
    }

    [Fact]
    public void AssumeRole_RejectsSixtyFiveCharacterSessionName()
    {
        var name = new string('a', 65);

        Assert.False(StsRequestParser.TryParse(
            Params(("Action", "AssumeRole"), ("RoleSessionName", name)),
            out _,
            out var error));
        Assert.Equal(StsErrorCodes.ValidationError, error!.Code);
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"Version\":\"2012-10-17\"}", true)]
    [InlineData("{\"Version\":", false)]
    [InlineData("[]", false)]
    [InlineData("null", false)]
    public void AssumeRole_ValidatesPolicyJson(string policy, bool expected)
    {
        var parsed = StsRequestParser.TryParse(
            Params(("Action", "AssumeRole"), ("RoleSessionName", "session"), ("Policy", policy)),
            out var request,
            out var error);

        Assert.Equal(expected, parsed);
        if (expected)
        {
            Assert.Equal(policy, request!.Policy);
            Assert.Null(error);
        }
        else
        {
            Assert.Equal(StsErrorCodes.MalformedPolicyDocument, error!.Code);
        }
    }

    [Fact]
    public void AssumeRole_RejectsOversizedPolicy()
    {
        var policy = "{\"Version\":\"" + new string('a', StsLimits.MaxPolicyLength) + "\"}";

        Assert.False(StsRequestParser.TryParse(
            Params(("Action", "AssumeRole"), ("RoleSessionName", "session"), ("Policy", policy)),
            out _,
            out var error));
        Assert.Equal(StsErrorCodes.ValidationError, error!.Code);
    }

    [Fact]
    public void GetSessionToken_IgnoresPolicyAndSessionName()
    {
        Assert.True(StsRequestParser.TryParse(
            Params(
                ("Action", "GetSessionToken"),
                ("RoleSessionName", "not-used"),
                ("Policy", "{}")),
            out var request,
            out _));

        Assert.Null(request!.Policy);
        Assert.Equal(string.Empty, request.RoleSessionName);
    }

    [Fact]
    public void Parse_IsCaseInsensitive()
    {
        Assert.True(StsRequestParser.TryParse(
            Params(("action", "assumerole"), ("rolesessionname", "session")),
            out var request,
            out _));

        Assert.Equal(StsAction.AssumeRole, request!.Action);
        Assert.Equal("session", request.RoleSessionName);
    }

    [Fact]
    public void ToParameterMap_KeepsFirstValuePerKey()
    {
        var map = StsRequestParser.ToParameterMap(new[]
        {
            new KeyValuePair<string, IEnumerable<string>>("Action", new[] { "AssumeRole", "GetSessionToken" }),
            new KeyValuePair<string, IEnumerable<string>>("DurationSeconds", new[] { "1800" }),
        });

        Assert.Equal("AssumeRole", map["action"]);
        Assert.Equal("1800", map["DURATIONSECONDS"]);
    }
}
