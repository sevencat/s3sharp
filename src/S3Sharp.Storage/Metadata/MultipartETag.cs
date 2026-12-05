using System.Security.Cryptography;

namespace S3Sharp.Storage.Metadata;

/// <summary>
/// Derives the S3 multipart ETag from the MD5 ETags of the parts: the digest of the concatenated
/// part digests, suffixed with <c>-partCount</c>.
/// </summary>
public static class MultipartETag
{
    /// <summary>Computes the quoted multipart ETag for <paramref name="parts"/> in the given order.</summary>
    /// <exception cref="ArgumentException"><paramref name="parts"/> is empty.</exception>
    /// <exception cref="MetadataConflictException">A part ETag is not a quoted MD5 hex digest.</exception>
    public static string Compute(IReadOnlyList<MultipartPartRecord> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0)
        {
            throw new ArgumentException("At least one part is required.", nameof(parts));
        }

        var digests = new byte[parts.Count * 16];
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            var value = part.ETag.Length >= 2 && part.ETag[0] == '"' && part.ETag[^1] == '"'
                ? part.ETag[1..^1]
                : part.ETag;

            byte[] digest;
            try
            {
                digest = Convert.FromHexString(value);
            }
            catch (FormatException exception)
            {
                throw new MetadataConflictException(
                    $"Part {part.PartNumber} has an ETag that is not an MD5 hex digest.",
                    exception);
            }

            if (digest.Length != 16)
            {
                throw new MetadataConflictException(
                    $"Part {part.PartNumber} has an ETag that is not an MD5 hex digest.");
            }

            digest.CopyTo(digests, index * 16);
        }

        var etag = Convert.ToHexString(MD5.HashData(digests)).ToLowerInvariant();
        return $"\"{etag}-{parts.Count}\"";
    }
}
