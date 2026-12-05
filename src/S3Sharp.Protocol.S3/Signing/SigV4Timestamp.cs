using System.Globalization;

namespace S3Sharp.Protocol.S3.Signing;

/// <summary>ISO 8601 basic timestamps as used by SigV4 (<c>20130524T000000Z</c>).</summary>
internal static class SigV4Timestamp
{
    private const string Format = "yyyyMMdd'T'HHmmss'Z'";

    public static bool TryParse(string? value, out DateTimeOffset timestamp)
    {
        timestamp = default;

        return DateTimeOffset.TryParseExact(
            value,
            Format,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }

    public static string FormatValue(DateTimeOffset timestamp)
        => timestamp.ToUniversalTime().ToString(Format, CultureInfo.InvariantCulture);
}
