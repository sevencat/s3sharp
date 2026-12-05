namespace S3Sharp.Protocol.S3.Signing;

/// <summary>Policy knobs for <see cref="SigV4Verifier"/>.</summary>
public sealed class SigV4VerificationOptions
{
    /// <summary>The service the credential scope must name.</summary>
    public string ExpectedService { get; init; } = "s3";

    /// <summary>
    /// When set, the credential scope must name this region. Leave <see langword="null"/>
    /// to accept any region the client chose.
    /// </summary>
    public string? ExpectedRegion { get; init; }

    /// <summary>How far the request timestamp may differ from the server clock.</summary>
    public TimeSpan MaxClockSkew { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>The longest presigned URL lifetime accepted.</summary>
    public TimeSpan MaxPresignLifetime { get; init; } = TimeSpan.FromDays(7);
}
