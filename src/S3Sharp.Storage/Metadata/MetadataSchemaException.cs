namespace S3Sharp.Storage.Metadata;

/// <summary>
/// Raised when a metadata database cannot be used by this build, for example because it was
/// written by a newer schema version that would otherwise be silently downgraded.
/// </summary>
public sealed class MetadataSchemaException : Exception
{
    public MetadataSchemaException(string message)
        : base(message)
    {
    }

    public MetadataSchemaException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
