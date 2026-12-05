using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace S3Sharp.Storage.Data;

/// <summary>
/// Path rules for the XlFs layout: <c>objects/&lt;bucketHash&gt;/&lt;objectId&gt;/xl.meta</c> alongside the
/// object's single payload file, where the bucket hash is the first four bytes of the SHA-256 of the
/// UTF-8 bucket name in lowercase hex.
/// </summary>
public static class XlLayout
{
    public const string ObjectsDirectoryName = "objects";
    public const string ManifestFileName = "xl.meta";
    public const string PayloadFileName = "data";
    public const string PartManifestFileName = "part.meta";
    public const string DiskFormatFileName = "xl.format.json";

    /// <summary>Relative directory holding every object of a bucket.</summary>
    public static string ObjectRelativePath(string bucket, string objectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(bucket);
        ArgumentException.ThrowIfNullOrEmpty(objectId);

        return Path.Combine(ObjectsDirectoryName, BucketHash(bucket), objectId);
    }

    public static string ManifestRelativePath(string bucket, string objectId)
    {
        return Path.Combine(ObjectRelativePath(bucket, objectId), ManifestFileName);
    }

    /// <summary>Relative path of the single payload file of an object.</summary>
    public static string PayloadRelativePath(string bucket, string objectId)
    {
        return Path.Combine(ObjectRelativePath(bucket, objectId), PayloadFileName);
    }

    /// <summary>
    /// Directory name of one uploaded part. A multipart upload writes each part into its own
    /// directory so completing it only has to merge manifests, never re-encode the payload.
    /// </summary>
    public static string PartDirectoryName(int partNumber)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(partNumber, 1);

        return "part." + partNumber.ToString("D2", CultureInfo.InvariantCulture);
    }

    public static string PartRelativePath(string bucket, string objectId, int partNumber)
    {
        return Path.Combine(ObjectRelativePath(bucket, objectId), PartDirectoryName(partNumber));
    }

    /// <summary>
    /// Relative path of the manifest describing one uploaded part. It lives inside the part
    /// directory so completing an upload can merge manifests without re-reading the payload.
    /// </summary>
    public static string PartManifestRelativePath(string bucket, string objectId, int partNumber)
    {
        return Path.Combine(PartRelativePath(bucket, objectId, partNumber), PartManifestFileName);
    }

    /// <summary>Relative path of the single payload file of one uploaded part.</summary>
    public static string PartPayloadRelativePath(string bucket, string objectId, int partNumber)
    {
        return Path.Combine(PartRelativePath(bucket, objectId, partNumber), PayloadFileName);
    }

    /// <summary>Four lowercase hex characters derived from the bucket name.</summary>
    public static string BucketHash(string bucket)
    {
        ArgumentNullException.ThrowIfNull(bucket);

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(bucket));
        return Convert.ToHexString(digest, 0, 4).ToLowerInvariant();
    }
}
