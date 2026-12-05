namespace S3Sharp.Storage.Data;

/// <summary>
/// Raised when an on-disk metadata document cannot be trusted: malformed or truncated JSON, a
/// missing required field, or a format version this build does not understand.
/// </summary>
public sealed class XlManifestException : Exception
{
    public XlManifestException(string message)
        : base(message)
    {
    }

    public XlManifestException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
