namespace S3Sharp.Protocol.S3.Signing;

/// <summary>
/// A presigned URL produced by <see cref="SigV4RequestSigner"/>: the encoded
/// absolute URL and the decoded query parameters it carries.
/// </summary>
public sealed class SigV4PresignedUrl
{
    internal SigV4PresignedUrl(string url, IReadOnlyList<KeyValuePair<string, string>> query)
    {
        Url = url;
        Query = query;
    }

    /// <summary>The absolute URL, including the <c>X-Amz-Signature</c> parameter.</summary>
    public string Url { get; }

    /// <summary>
    /// The decoded query parameters, including the generated <c>X-Amz-*</c>
    /// parameters, in the order the URL prints them.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> Query { get; }
}
