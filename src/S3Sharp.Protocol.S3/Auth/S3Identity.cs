namespace S3Sharp.Protocol.S3.Auth;

/// <summary>
/// The identity a verified S3 request acts as. A static access key carries no
/// <see cref="ParentAccessKeyId"/>; a temporary session credential does.
/// </summary>
/// <param name="IsAnonymous">
/// True for a request that carried no signature at all. Anonymous callers have
/// no credentials, so the data plane may only let them read a bucket that a
/// bucket policy opens to <c>"Principal": "*"</c>.
/// </param>
public sealed record S3Identity(
    string AccessKeyId,
    bool IsRoot,
    string? ParentAccessKeyId = null,
    string? PolicyJson = null,
    bool IsAnonymous = false)
{
    /// <summary>The identity of an unsigned request.</summary>
    public static S3Identity Anonymous { get; } =
        new("anonymous", IsRoot: false, IsAnonymous: true);

    /// <summary>True when the credential was issued by an AssumeRole session.</summary>
    public bool IsTemporary => ParentAccessKeyId is not null;
}
