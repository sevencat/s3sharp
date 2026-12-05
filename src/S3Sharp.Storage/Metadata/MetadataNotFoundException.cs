namespace S3Sharp.Storage.Metadata;

/// <summary>A metadata operation referenced a bucket or version that does not exist.</summary>
public sealed class MetadataNotFoundException : Exception
{
    public MetadataNotFoundException(string message) : base(message)
    {
    }

    public MetadataNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
