using System.Text;

namespace S3Sharp.Storage.Metadata;

/// <summary>
/// Converts object keys between strings and the UTF-8 bytes stored in <c>object.key</c>.
/// </summary>
/// <remarks>
/// Keys live in a BLOB column so SQLite's memcmp ordering is the byte-wise ordering S3 uses
/// for ListObjectsV2. Both directions use a strict UTF-8 codec: an unpaired surrogate or a
/// corrupt row fails loudly instead of being silently replaced with U+FFFD, which would change
/// the key's identity.
/// </remarks>
public static class S3KeyCodec
{
    private static readonly UTF8Encoding Utf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Encodes <paramref name="key"/> to UTF-8 without a byte-order mark.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="EncoderFallbackException"><paramref name="key"/> contains an unpaired surrogate.</exception>
    public static byte[] Encode(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Utf8.GetBytes(key);
    }

    /// <summary>Decodes a key previously written by <see cref="Encode"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="DecoderFallbackException"><paramref name="value"/> is not valid UTF-8.</exception>
    public static string Decode(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Utf8.GetString(value);
    }

    /// <inheritdoc cref="Decode(byte[])"/>
    public static string Decode(ReadOnlySpan<byte> value) => Utf8.GetString(value);
}
