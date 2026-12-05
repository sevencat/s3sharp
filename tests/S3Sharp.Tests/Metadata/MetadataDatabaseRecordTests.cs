using System.Text;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Metadata;

public sealed class MetadataDatabaseRecordTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("photos/2026/12/05/cat.jpg")]
    [InlineData("folder name/with spaces.txt")]
    [InlineData("目录/文件.txt")]
    [InlineData("é")]
    [InlineData("😀")]
    public void KeyCodec_RoundTripsEveryKeyShape(string key)
    {
        var encoded = S3KeyCodec.Encode(key);

        Assert.Equal(Encoding.UTF8.GetBytes(key), encoded);
        Assert.Equal(key, S3KeyCodec.Decode(encoded));
        Assert.Equal(key, S3KeyCodec.Decode(encoded.AsSpan()));
    }

    [Fact]
    public void KeyCodec_SortsByUtf8BytesNotUtf16CodeUnits()
    {
        // The emoji is a surrogate pair in UTF-16, where it would sort before the CJK letter;
        // in UTF-8 its lead byte 0xF0 sorts after 0xE7, which is the order S3 lists keys in.
        var keys = new[] { "b", "😀", "é", "a/b", "猫", "a", "B", "a b" };

        var ordered = keys
            .Select(S3KeyCodec.Encode)
            .OrderBy(encoded => encoded, ByteArrayComparer.Instance)
            .Select(S3KeyCodec.Decode)
            .ToArray();

        Assert.Equal(new[] { "B", "a", "a b", "a/b", "b", "é", "猫", "😀" }, ordered);
    }

    [Fact]
    public void KeyCodec_RejectsValuesThatWouldNotRoundTrip()
    {
        Assert.Throws<ArgumentNullException>(() => S3KeyCodec.Encode(null!));
        Assert.Throws<ArgumentNullException>(() => S3KeyCodec.Decode((byte[])null!));

        // An unpaired surrogate would otherwise be replaced with U+FFFD.
        Assert.Throws<EncoderFallbackException>(() => S3KeyCodec.Encode("\uD800"));
        Assert.Throws<EncoderFallbackException>(() => S3KeyCodec.Encode("a\uDC00b"));

        // A truncated multi-byte sequence must not decode to a different key.
        Assert.Throws<DecoderFallbackException>(() => S3KeyCodec.Decode(new byte[] { 0xC3 }));
        Assert.Throws<DecoderFallbackException>(() => S3KeyCodec.Decode(new byte[] { 0xED, 0xA0, 0x80 }));
    }

    [Fact]
    public void Records_CompareByValue()
    {
        var record = new ObjectRecord(
            "photos", "cat.jpg", "v1", IsLatest: true, IsDeleteMarker: false,
            Size: 5, ETag: "\"etag\"", LastModifiedMs: 100, ContentType: "image/jpeg",
            StorageClass: "STANDARD", MetadataJson: "{}", OwnerId: "owner", BlobPath: "blobs/1");

        Assert.Equal(record, record with { });
        Assert.NotEqual(record, record with { Size = 6 });

        var key = new ObjectVersionKey("photos", "cat.jpg", "v1");
        Assert.Equal(new ObjectVersionKey("photos", "cat.jpg", "v1"), key);
        Assert.NotEqual(new ObjectVersionKey("photos", "cat.jpg", "v2"), key);

        Assert.Equal(new MultipartPartKey("upload-1", 1), new MultipartPartKey("upload-1", 1));
        Assert.NotEqual(new MultipartPartKey("upload-1", 1), new MultipartPartKey("upload-1", 2));
    }

    [Fact]
    public void BucketVersioning_NamesMatchTheSchemaCheckValues()
    {
        // The DDL pins these literals; records are written with ToString(), so a rename must
        // fail here rather than at insert time.
        Assert.Equal(new[] { "Off", "Enabled", "Suspended" }, Enum.GetNames<BucketVersioning>());
        Assert.Equal(new[] { "Enabled", "Disabled" }, Enum.GetNames<AccessKeyStatus>());
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            return x.AsSpan().SequenceCompareTo(y);
        }
    }
}
