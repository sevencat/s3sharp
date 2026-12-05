namespace S3Sharp.Protocol.S3.Auth;

/// <summary>
/// The identity a verified S3 request acts as. A static access key carries no
/// <see cref="ParentAccessKeyId"/>; a temporary session credential does.
/// </summary>
public sealed record S3Identity(
    string AccessKeyId,
    bool IsRoot,
    string? ParentAccessKeyId = null,
    string? PolicyJson = null)
{
    /// <summary>True when the credential was issued by an AssumeRole session.</summary>
    public bool IsTemporary => ParentAccessKeyId is not null;
}
