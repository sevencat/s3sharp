namespace S3Sharp.Storage.Metadata;

/// <summary>The parameters of one <c>ListObjectsV2</c> page.</summary>
/// <param name="Prefix">Only keys with this byte prefix are considered.</param>
/// <param name="Delimiter">Keys are grouped into common prefixes at the first occurrence of this string.</param>
/// <param name="MaxKeys">Page size; values above 1000 are clamped, zero returns an empty page.</param>
/// <param name="ContinuationToken">Opaque token from the previous page's <see cref="ObjectListing.NextContinuationToken"/>.</param>
/// <param name="StartAfter">Skip every key up to and including this one; ignored when a token is supplied.</param>
public sealed record ListObjectsOptions(
    string? Prefix = null,
    string? Delimiter = null,
    int MaxKeys = 1000,
    string? ContinuationToken = null,
    string? StartAfter = null);

/// <summary>One page of a latest-only object listing.</summary>
/// <param name="Objects">Object versions in UTF-8 key order, excluding delete markers.</param>
/// <param name="CommonPrefixes">Distinct prefixes folded by the delimiter, in key order.</param>
/// <param name="IsTruncated">Whether more entries remain after this page.</param>
/// <param name="NextContinuationToken">The token that resumes after this page, or <see langword="null"/> when complete.</param>
public sealed record ObjectListing(
    IReadOnlyList<ObjectRecord> Objects,
    IReadOnlyList<string> CommonPrefixes,
    bool IsTruncated,
    string? NextContinuationToken);
