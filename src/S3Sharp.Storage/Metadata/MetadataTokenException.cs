namespace S3Sharp.Storage.Metadata;

/// <summary>A listing continuation token is malformed or was not produced by this store.</summary>
public sealed class MetadataTokenException : Exception
{
    public MetadataTokenException(string message) : base(message)
    {
    }

    public MetadataTokenException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
