namespace S3Sharp.Protocol.S3.Routing;

/// <summary>
/// Hostname and path rules used to turn a raw request target into an
/// <see cref="S3Address"/>. All values are configuration, never per-request state.
/// </summary>
public sealed class S3AddressingOptions
{
    /// <summary>
    /// Canonical path-style host, for example <c>api.example.com</c>. A request to
    /// this host always reads the bucket from the first path segment. Leave empty to
    /// treat every host that does not match <see cref="DomainSuffix"/> as path-style.
    /// The value is compared without port or trailing dot.
    /// </summary>
    public string ServiceHost { get; set; } = string.Empty;

    /// <summary>
    /// Suffix that virtual-hosted bucket subdomains are prepended to, for example
    /// <c>example.com</c> for <c>photos.example.com</c>. Leave empty to disable
    /// virtual-hosted addressing. The leading dot is optional.
    /// </summary>
    public string DomainSuffix { get; set; } = string.Empty;

    /// <summary>
    /// Same-origin path alias for browsers, for example <c>/s3</c> so that
    /// <c>/s3/photos/cat.jpg</c> resolves like <c>/photos/cat.jpg</c>. Matching is
    /// segment-aware and case-insensitive. <see langword="null"/> or empty disables it.
    /// </summary>
    public string? AliasPrefix { get; set; }

    /// <summary>
    /// Never infer the bucket from the host. AWS SDKs set this when configured with
    /// <c>ForcePathStyle = true</c>, and it also keeps a wildcard development domain
    /// from being mistaken for a virtual-hosted bucket.
    /// </summary>
    public bool ForcePathStyle { get; set; }
}
