using System.Text;

namespace S3Sharp.Protocol.S3.Validation;

/// <summary>Validates S3 bucket names and object keys against AWS limits.</summary>
public static class S3NameValidator
{
    public const int MinBucketNameLength = 3;
    public const int MaxBucketNameLength = 63;
    public const int MaxObjectKeyBytes = 1024;

    /// <summary>
    /// A bucket name is 3-63 lowercase letters, digits, dots and hyphens; it must
    /// start and end alphanumerically, must not look like an IPv4 address, and must
    /// not use a reserved prefix or suffix.
    /// </summary>
    public static bool IsValidBucketName(string? name)
    {
        if (name is null || name.Length < MinBucketNameLength || name.Length > MaxBucketNameLength)
        {
            return false;
        }

        if (name[0] is '.' or '-' || name[^1] is '.' or '-')
        {
            return false;
        }

        if (name.StartsWith("xn--", StringComparison.Ordinal)
            || name.StartsWith("sthree-", StringComparison.Ordinal)
            || name.EndsWith("-s3alias", StringComparison.Ordinal)
            || name.EndsWith("--ol-s3", StringComparison.Ordinal))
        {
            return false;
        }

        var previousWasDot = false;
        foreach (var ch in name)
        {
            if (ch == '.')
            {
                if (previousWasDot)
                {
                    return false;
                }

                previousWasDot = true;
                continue;
            }

            previousWasDot = false;

            if (ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            {
                return false;
            }
        }

        return !IsIpv4Address(name);
    }

    /// <summary>An object key is 1-1024 UTF-8 bytes and contains no NUL character.</summary>
    public static bool IsValidObjectKey(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return false;
        }

        if (Encoding.UTF8.GetByteCount(key) > MaxObjectKeyBytes)
        {
            return false;
        }

        return key.IndexOf('\0') < 0;
    }

    private static bool IsIpv4Address(string name)
    {
        var parts = name.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3)
            {
                return false;
            }

            foreach (var ch in part)
            {
                if (ch is < '0' or > '9')
                {
                    return false;
                }
            }

            if (!int.TryParse(part, out var value) || value > 255)
            {
                return false;
            }
        }

        return true;
    }
}
