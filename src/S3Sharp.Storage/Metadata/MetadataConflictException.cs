namespace S3Sharp.Storage.Metadata;

/// <summary>
/// A metadata write conflicts with existing state, such as creating a bucket that already exists
/// or deleting a bucket that still holds objects or uploads.
/// </summary>
public sealed class MetadataConflictException : Exception
{
    public MetadataConflictException(string message) : base(message)
    {
    }

    public MetadataConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
