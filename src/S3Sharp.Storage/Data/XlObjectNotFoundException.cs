namespace S3Sharp.Storage.Data;

/// <summary>Raised when the payload of an object cannot be found in the storage root.</summary>
public sealed class XlObjectNotFoundException : Exception
{
    public XlObjectNotFoundException(string bucket, string key, string? versionId)
        : base($"The payload of '{key}' in bucket '{bucket}' (version '{versionId ?? "current"}') is missing from the storage root.")
    {
        Bucket = bucket;
        Key = key;
        VersionId = versionId;
    }

    public XlObjectNotFoundException(string message)
        : base(message)
    {
    }

    public XlObjectNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public string? Bucket { get; }

    public string? Key { get; }

    public string? VersionId { get; }
}
