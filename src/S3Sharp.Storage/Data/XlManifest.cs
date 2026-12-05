using System.Text.Json.Serialization;

namespace S3Sharp.Storage.Data;

/// <summary>
/// Version stamp shared by <c>xl.meta</c> and <c>xl.format.json</c>. A reader refuses anything
/// newer instead of guessing, so the number only moves when a change would be misread otherwise.
/// </summary>
public static class XlManifestVersion
{
    public const int Current = 1;
}

/// <summary>
/// Identity of one storage directory. Written once at its root when the directory is first adopted
/// and read on every start-up so a directory belonging to another deployment, or a wiped one, is
/// rejected rather than silently adopted.
/// </summary>
public sealed record XlDiskFormat(
    int FormatVersion,
    string DiskId,
    int SetIndex,
    DateTimeOffset CreatedAt);

/// <summary>
/// One part of an object: the file that holds its bytes and how to check it after reading it back.
/// A single <c>PutObject</c> has exactly one part so that the read path does not need a second
/// shape; multipart uploads append further parts in <c>PartNumber</c> order.
/// </summary>
public sealed record XlPartManifest(
    int PartNumber,
    string Name,
    long Size,
    string ETag,
    string ChecksumSha256,
    string PayloadPath);

/// <summary>
/// The <c>xl.meta</c> document written next to an object's payload. Property names are the on-disk
/// names, so they are serialized as written rather than through a naming policy.
/// </summary>
public sealed record XlObjectManifest(
    int FormatVersion,
    string Bucket,
    string Key,
    string VersionId,
    string ObjectId,
    string ETag,
    long ContentLength,
    string ContentType,
    long LastModifiedMs,
    bool IsDeleteMarker,
    IReadOnlyList<XlPartManifest> Parts,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyDictionary<string, string> Tags,
    string? CacheControl,
    string? ContentDisposition);

/// <summary>
/// Source-generated metadata for the on-disk documents. Case-sensitive property names and ignored
/// unknown properties keep the reader tolerant of fields a newer writer added while still catching
/// the mistakes that matter (a renamed field shows up as missing).
/// </summary>
[JsonSerializable(typeof(XlObjectManifest))]
[JsonSerializable(typeof(XlPartManifest))]
[JsonSerializable(typeof(XlDiskFormat))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
internal sealed partial class XlJsonContext : JsonSerializerContext;
