using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using S3Sharp.Protocol.S3.Integrity;
using S3Sharp.Protocol.S3.Serialization;
using S3Sharp.Protocol.S3.Signing;
using S3Sharp.Protocol.S3.Streaming;
using Xunit;

namespace S3Sharp.Tests.Streaming;

public sealed class AwsChunkedTests
{
    private const string Secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string AccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string Date = "20130524";
    private const string Region = "us-east-1";
    private const string Service = "s3";
    private const string Timestamp = "20130524T000000Z";
    private const string Scope = Date + "/" + Region + "/" + Service + "/aws4_request";
    private const string EmptyHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    // sigv4-streaming.html: 66560 bytes of 'a' framed as 65536 + 1024 + 0.
    private const string PlainSeed = "4f232c4386841ef735655705268965c44a0e4690baa4adea153f7db9fa80a0a9";
    private const string PlainChunk1 = "ad80c730a21e5b8d04586a2213dd63b9a0e99e0e2307b0ade35a65485a288648";
    private const string PlainChunk2 = "0055627c9e194cb4542bae2aa5492e3c1575bbb81b612b7d234b86a503ef5497";
    private const string PlainChunk3 = "b6c6ea8a5354eaf15b3cb7646744f4275b71ea724fed81ceb9323e279d449df9";

    // sigv4-streaming-trailers.html: same payload with a signed CRC32C trailer.
    private const string TrailerSeed = "106e2a8a18243abcf37539882f36619c00e2dfc72633413f02d3b74544bfeb8e";
    private const string TrailerChunk1 = "b474d8862b1487a5145d686f57f013e54db672cee1c953b3010fb58501ef5aa2";
    private const string TrailerChunk2 = "1c1344b170168f8e65b41376b44b20fe354e373826ccbbe2c1d40a8cae51e5c7";
    private const string TrailerChunk3 = "2ca2aba2005185cf7159c6277faf83795951dd77a3a99e6e65d5c9f85863f992";
    private const string TrailerSignature = "d81f82fc3505edab99d459891051a732e8730629a2e4a59689829ca17fe2e435";
    private const string TrailerValue = "sOO8/Q==";

    // An arbitrary well-formed seed for bodies this test signs itself.
    private const string Seed = "c4afb1cc5771d871763a393e44b703571b55cc28424d1a5e86da6ed3c154a4b9";

    private sealed record BuiltBody(byte[] Body, IReadOnlyList<string> Signatures, string? TrailerSignature);

    [Theory]
    [InlineData(AwsChunkedPayloadType.SignedValue, true)]
    [InlineData(AwsChunkedPayloadType.SignedTrailerValue, true)]
    [InlineData(AwsChunkedPayloadType.UnsignedTrailerValue, true)]
    [InlineData("UNSIGNED-PAYLOAD", false)]
    [InlineData("streaming-aws4-hmac-sha256-payload", false)]
    [InlineData("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsAwsChunked_RecognisesOnlyTheFramedPayloadLiterals(string? payloadHash, bool expected)
    {
        Assert.Equal(expected, AwsChunkedStream.IsAwsChunked(payloadHash));
        Assert.Equal(expected, AwsChunkedPayloadType.TryParse(payloadHash, out var payloadType));

        if (expected)
        {
            Assert.NotNull(payloadType);
            Assert.Equal(payloadHash, payloadType!.Value);
        }
        else
        {
            Assert.Null(payloadType);
        }
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("66560", 66560L)]
    [InlineData("-1", null)]
    [InlineData("", null)]
    [InlineData("abc", null)]
    [InlineData(null, null)]
    public void ParseDecodedContentLength_AcceptsOnlyNonNegativeIntegers(string? value, long? expected)
        => Assert.Equal(expected, AwsChunkedStream.ParseDecodedContentLength(value));

    [Fact]
    public void ParseTrailerNames_SplitsAndTrimsTheDeclaredList()
    {
        Assert.Empty(AwsChunkedStream.ParseTrailerNames(null));
        Assert.Empty(AwsChunkedStream.ParseTrailerNames("  "));
        Assert.Equal(
            new[] { "x-amz-checksum-crc32c" },
            AwsChunkedStream.ParseTrailerNames("x-amz-checksum-crc32c"));
        Assert.Equal(
            new[] { "x-amz-checksum-crc32", "x-amz-checksum-crc32c" },
            AwsChunkedStream.ParseTrailerNames("x-amz-checksum-crc32, x-amz-checksum-crc32c"));
    }

    [Fact]
    public void Construction_RequiresSignatureForSignedPayloads()
        => Assert.Throws<ArgumentException>(() => new AwsChunkedStream(
            new MemoryStream(),
            AwsChunkedPayloadType.Signed));

    [Fact]
    public void Construction_RequiresDeclaredTrailersForTrailerPayloads()
        => Assert.Throws<ArgumentException>(() => new AwsChunkedStream(
            new MemoryStream(),
            AwsChunkedPayloadType.UnsignedTrailer));

    [Fact]
    public void Construction_RejectsMissingInnerStream()
        => Assert.Throws<ArgumentNullException>(() => new AwsChunkedStream(
            null!,
            AwsChunkedPayloadType.Signed,
            CreateSignature(Seed)));

    [Fact]
    public async Task SignedPayload_MatchesAwsStreamingExample()
    {
        var built = BuildSigned(
            new[] { Repeat((byte)'a', 65536), Repeat((byte)'a', 1024) },
            PlainSeed);

        Assert.Equal(
            new[] { PlainChunk1, PlainChunk2, PlainChunk3 },
            built.Signatures);

        using var stream = Open(built.Body, AwsChunkedPayloadType.Signed, CreateSignature(PlainSeed));
        var decoded = await ReadAllAsync(stream);

        Assert.Equal(66560, decoded.Length);
        Assert.Equal(66560, decoded.Count(value => value == (byte)'a'));
        Assert.Equal(66560, stream.DecodedLength);
        Assert.Null(stream.ComputedChecksum);
    }

    [Fact]
    public async Task SignedPayloadWithTrailer_MatchesAwsStreamingTrailerExample()
    {
        var built = BuildSigned(
            new[] { Repeat((byte)'a', 65536), Repeat((byte)'a', 1024) },
            TrailerSeed,
            "x-amz-checksum-crc32c:" + TrailerValue);

        Assert.Equal(
            new[] { TrailerChunk1, TrailerChunk2, TrailerChunk3 },
            built.Signatures);
        Assert.Equal(TrailerSignature, built.TrailerSignature);

        using var stream = Open(
            built.Body,
            AwsChunkedPayloadType.SignedTrailer,
            CreateSignature(TrailerSeed),
            expectedDecodedLength: 66560,
            allowedTrailers: new[] { "x-amz-checksum-crc32c" },
            checksumAlgorithm: S3ChecksumAlgorithm.Crc32C);

        var decoded = await ReadAllAsync(stream);

        Assert.Equal(66560, decoded.Length);
        Assert.Equal(66560, stream.DecodedLength);
        Assert.Equal(TrailerValue, stream.Trailers["x-amz-checksum-crc32c"]);
        Assert.Equal(TrailerValue, stream.ComputedChecksum);
    }

    [Fact]
    public async Task UnsignedTrailerPayload_DecodesAndVerifiesItsChecksum()
    {
        var payload = Encoding.ASCII.GetBytes("hello aws-chunked world");
        var checksum = Crc32Base64(payload);
        var body = BuildUnsigned(
            new[] { payload },
            "x-amz-checksum-crc32:" + checksum);

        using var stream = Open(
            body,
            AwsChunkedPayloadType.UnsignedTrailer,
            expectedDecodedLength: payload.Length,
            allowedTrailers: new[] { "x-amz-checksum-crc32" },
            checksumAlgorithm: S3ChecksumAlgorithm.Crc32);

        var decoded = await ReadAllAsync(stream);

        Assert.Equal(payload, decoded);
        Assert.Equal(checksum, stream.Trailers["x-amz-checksum-crc32"]);
        Assert.Equal(checksum, stream.ComputedChecksum);
    }

    [Fact]
    public async Task RejectedWhenChunkSignatureIsCorrupted()
    {
        var built = BuildSigned(new[] { Encoding.ASCII.GetBytes("hello world") }, Seed);
        var corrupted = CorruptSignature(built.Body, "chunk-signature=");

        using var stream = Open(corrupted, AwsChunkedPayloadType.Signed, CreateSignature(Seed));

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.SignatureDoesNotMatch, failure.ErrorCode);
        Assert.Equal(403, failure.StatusCode);
    }

    [Fact]
    public async Task RejectedWhenTrailerSignatureIsCorrupted()
    {
        var built = BuildSigned(
            new[] { Encoding.ASCII.GetBytes("hello world") },
            Seed,
            "x-amz-checksum-crc32:" + Crc32Base64(Encoding.ASCII.GetBytes("hello world")));

        var corrupted = CorruptSignature(built.Body, "x-amz-trailer-signature:", last: true);

        using var stream = Open(
            corrupted,
            AwsChunkedPayloadType.SignedTrailer,
            CreateSignature(Seed),
            allowedTrailers: new[] { "x-amz-checksum-crc32" },
            checksumAlgorithm: S3ChecksumAlgorithm.Crc32);

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.SignatureDoesNotMatch, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenTrailerSignatureIsMissing()
    {
        var payload = Encoding.ASCII.GetBytes("hello world");
        var built = BuildSigned(
            new[] { payload },
            Seed,
            "x-amz-checksum-crc32:" + Crc32Base64(payload));
        var body = RemoveLine(built.Body, "x-amz-trailer-signature:");

        using var stream = Open(
            body,
            AwsChunkedPayloadType.SignedTrailer,
            CreateSignature(Seed),
            allowedTrailers: new[] { "x-amz-checksum-crc32" });

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.IncompleteBody, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenTrailerWasNotDeclared()
    {
        var payload = Encoding.ASCII.GetBytes("hello world");
        var body = BuildUnsigned(
            new[] { payload },
            "x-amz-checksum-crc32:" + Crc32Base64(payload));

        using var stream = Open(
            body,
            AwsChunkedPayloadType.UnsignedTrailer,
            allowedTrailers: Array.Empty<string>());

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.InvalidRequest, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenDeclaredTrailerIsMissing()
    {
        var payload = Encoding.ASCII.GetBytes("hello world");
        var body = BuildUnsigned(
            new[] { payload },
            "x-amz-checksum-crc32:" + Crc32Base64(payload));

        using var stream = Open(
            body,
            AwsChunkedPayloadType.UnsignedTrailer,
            allowedTrailers: new[] { "x-amz-checksum-crc32", "x-amz-checksum-crc32c" });

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.IncompleteBody, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenChecksumDoesNotMatch()
    {
        var payload = Encoding.ASCII.GetBytes("hello world");
        var body = BuildUnsigned(new[] { payload }, "x-amz-checksum-crc32:AAAAAA==");

        using var stream = Open(
            body,
            AwsChunkedPayloadType.UnsignedTrailer,
            allowedTrailers: new[] { "x-amz-checksum-crc32" },
            checksumAlgorithm: S3ChecksumAlgorithm.Crc32);

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.BadDigest, failure.ErrorCode);
        Assert.Equal(400, failure.StatusCode);
    }

    [Fact]
    public async Task RejectedWhenDecodedLengthDoesNotMatch()
    {
        var built = BuildSigned(new[] { Encoding.ASCII.GetBytes("hello world") }, Seed);

        using var stream = Open(
            built.Body,
            AwsChunkedPayloadType.Signed,
            CreateSignature(Seed),
            expectedDecodedLength: 5);

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.IncompleteBody, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenBodyEndsInsideAPayload()
    {
        var payload = Repeat((byte)'b', 4096);
        var built = BuildSigned(new[] { payload }, Seed);
        var truncated = built.Body[..200];

        using var stream = Open(truncated, AwsChunkedPayloadType.Signed, CreateSignature(Seed));

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.IncompleteBody, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenBodyEndsBeforeTheTerminatingChunk()
    {
        var built = BuildSigned(new[] { Encoding.ASCII.GetBytes("hello world") }, Seed, terminate: false);

        using var stream = Open(built.Body, AwsChunkedPayloadType.Signed, CreateSignature(Seed));

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.IncompleteBody, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenChunkSizeExceedsTheLimit()
    {
        var body = Encoding.ASCII.GetBytes("1000001\r\n");

        using var stream = Open(body, AwsChunkedPayloadType.UnsignedTrailer, allowedTrailers: Array.Empty<string>());

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.InvalidRequest, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenASignedChunkHasNoSignature()
    {
        var body = Encoding.ASCII.GetBytes("5\r\nhello\r\n");

        using var stream = Open(body, AwsChunkedPayloadType.Signed, CreateSignature(Seed));

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.InvalidRequest, failure.ErrorCode);
    }

    [Fact]
    public async Task RejectedWhenDataFollowsTheTerminatingChunkHeader()
    {
        var built = BuildSigned(new[] { Encoding.ASCII.GetBytes("hello world") }, Seed);
        var text = Encoding.Latin1.GetString(built.Body);
        var body = Encoding.Latin1.GetBytes(text[..^2] + "leftover\r\n\r\n");

        using var stream = Open(body, AwsChunkedPayloadType.Signed, CreateSignature(Seed));

        var failure = await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        Assert.Equal(S3ErrorCodes.InvalidRequest, failure.ErrorCode);
    }

    [Fact]
    public async Task FailureIsStickyAcrossReads()
    {
        var built = BuildSigned(new[] { Encoding.ASCII.GetBytes("hello world") }, Seed);
        var corrupted = CorruptSignature(built.Body, "chunk-signature=");

        using var stream = Open(corrupted, AwsChunkedPayloadType.Signed, CreateSignature(Seed));

        await Assert.ThrowsAsync<AwsChunkedException>(() => ReadAllAsync(stream));
        var again = await Assert.ThrowsAsync<AwsChunkedException>(
            () => stream.ReadAsync(new byte[16]).AsTask());

        Assert.Equal(S3ErrorCodes.SignatureDoesNotMatch, again.ErrorCode);
    }

    // --- helpers ---

    private static BuiltBody BuildSigned(
        IReadOnlyList<byte[]> chunks,
        string seed,
        string? checksumTrailer = null,
        bool terminate = true)
    {
        var signingKey = SigV4SigningKey.Derive(Secret, Date, Region, Service);
        var signatures = new List<string>(chunks.Count + 1);
        using var body = new MemoryStream();
        var previous = seed;

        foreach (var chunk in chunks)
        {
            var signature = ComputeChunkSignature(signingKey, previous, chunk);
            signatures.Add(signature);
            previous = signature;

            WriteChunkHeader(body, chunk.Length, signature);
            body.Write(chunk);
            body.Write("\r\n"u8);
        }

        string? trailerSignature = null;
        if (terminate)
        {
            var terminating = ComputeChunkSignature(signingKey, previous, ReadOnlySpan<byte>.Empty);
            signatures.Add(terminating);
            WriteChunkHeader(body, 0, terminating);

            if (checksumTrailer is null)
            {
                body.Write("\r\n"u8);
            }
            else
            {
                trailerSignature = ComputeTrailerSignature(signingKey, terminating, checksumTrailer);
                WriteTrailerBlock(body, checksumTrailer, trailerSignature);
            }
        }

        return new BuiltBody(body.ToArray(), signatures, trailerSignature);
    }

    private static byte[] BuildUnsigned(IReadOnlyList<byte[]> chunks, string? checksumTrailer)
    {
        using var body = new MemoryStream();

        foreach (var chunk in chunks)
        {
            WriteChunkHeader(body, chunk.Length, signature: null);
            body.Write(chunk);
            body.Write("\r\n"u8);
        }

        WriteChunkHeader(body, 0, signature: null);
        if (checksumTrailer is null)
        {
            body.Write("\r\n"u8);
        }
        else
        {
            WriteTrailerBlock(body, checksumTrailer, trailerSignature: null);
        }

        return body.ToArray();
    }

    private static void WriteChunkHeader(MemoryStream body, int length, string? signature)
    {
        var header = length.ToString("x", CultureInfo.InvariantCulture);
        if (signature is not null)
        {
            header += ";chunk-signature=" + signature;
        }

        body.Write(Encoding.Latin1.GetBytes(header + "\r\n"));
    }

    private static void WriteTrailerBlock(MemoryStream body, string checksumTrailer, string? trailerSignature)
    {
        body.Write(Encoding.Latin1.GetBytes(checksumTrailer + "\r\n"));
        if (trailerSignature is not null)
        {
            body.Write(Encoding.Latin1.GetBytes("x-amz-trailer-signature:" + trailerSignature + "\r\n"));
        }

        body.Write("\r\n"u8);
    }

    private static string ComputeChunkSignature(byte[] signingKey, string previous, ReadOnlySpan<byte> payload)
    {
        var stringToSign =
            "AWS4-HMAC-SHA256-PAYLOAD\n" + Timestamp + "\n" + Scope + "\n" +
            previous + "\n" + EmptyHash + "\n" + Sha256Hex(payload);

        return SigV4SigningKey.ComputeSignature(signingKey, stringToSign);
    }

    private static string ComputeTrailerSignature(byte[] signingKey, string previous, string checksumTrailer)
    {
        var canonical = Encoding.Latin1.GetBytes(checksumTrailer + "\n");
        var stringToSign =
            "AWS4-HMAC-SHA256-TRAILER\n" + Timestamp + "\n" + Scope + "\n" +
            previous + "\n" + Sha256Hex(canonical);

        return SigV4SigningKey.ComputeSignature(signingKey, stringToSign);
    }

    private static string Crc32Base64(ReadOnlySpan<byte> payload)
    {
        using var calculator = S3ChecksumCalculator.Create(S3ChecksumAlgorithm.Crc32);
        calculator.Append(payload);
        return calculator.ToBase64();
    }

    private static byte[] CorruptSignature(byte[] body, string marker, bool last = false)
    {
        var text = Encoding.Latin1.GetString(body);
        var index = last
            ? text.LastIndexOf(marker, StringComparison.Ordinal)
            : text.IndexOf(marker, StringComparison.Ordinal);

        Assert.True(index >= 0, $"Body does not contain '{marker}'.");
        var start = index + marker.Length;
        var replacement = text[start] == '0' ? '1' : '0';

        return Encoding.Latin1.GetBytes(text[..start] + replacement + text[(start + 1)..]);
    }

    private static byte[] RemoveLine(byte[] body, string prefix)
    {
        var text = Encoding.Latin1.GetString(body);
        var lines = text.Split("\r\n").ToList();
        var index = lines.FindIndex(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

        Assert.True(index >= 0, $"Body does not contain a '{prefix}' line.");
        lines.RemoveAt(index);

        return Encoding.Latin1.GetBytes(string.Join("\r\n", lines));
    }

    private static AwsChunkedSignature CreateSignature(string seed)
        => AwsChunkedSignature.Create(
            Timestamp,
            new SigV4CredentialScope(AccessKeyId, Date, Region, Service),
            seed,
            Secret);

    private static AwsChunkedStream Open(
        byte[] body,
        AwsChunkedPayloadType payloadType,
        AwsChunkedSignature? signature = null,
        long? expectedDecodedLength = null,
        IEnumerable<string>? allowedTrailers = null,
        S3ChecksumAlgorithm? checksumAlgorithm = null,
        int bufferSize = 4096)
        => new(
            new MemoryStream(body),
            payloadType,
            signature,
            expectedDecodedLength,
            allowedTrailers,
            checksumAlgorithm,
            bufferSize);

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static byte[] Repeat(byte value, int count)
    {
        var data = new byte[count];
        data.AsSpan().Fill(value);
        return data;
    }

    private static string Sha256Hex(ReadOnlySpan<byte> data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}

public sealed class AwsChunkedChecksumTests
{
    private static readonly byte[] CheckValue = Encoding.ASCII.GetBytes("123456789");

    [Theory]
    [InlineData(S3ChecksumAlgorithm.Crc32, "y/Q5Jg==")]
    [InlineData(S3ChecksumAlgorithm.Crc32C, "4waSgw==")]
    [InlineData(S3ChecksumAlgorithm.Crc64Nvme, "rosUhgp5mIg=")]
    public void Crc_MatchesThePublishedCheckValue(S3ChecksumAlgorithm algorithm, string expected)
    {
        using var calculator = S3ChecksumCalculator.Create(algorithm);
        calculator.Append(CheckValue);

        Assert.Equal(expected, calculator.ToBase64());
    }

    [Theory]
    [InlineData(S3ChecksumAlgorithm.Sha1)]
    [InlineData(S3ChecksumAlgorithm.Sha256)]
    public void Hash_MatchesTheFrameworkPrimitive(S3ChecksumAlgorithm algorithm)
    {
        using var calculator = S3ChecksumCalculator.Create(algorithm);
        calculator.Append(CheckValue);

        var expected = algorithm == S3ChecksumAlgorithm.Sha1
            ? Convert.ToBase64String(SHA1.HashData(CheckValue))
            : Convert.ToBase64String(SHA256.HashData(CheckValue));

        Assert.Equal(expected, calculator.ToBase64());
    }

    [Theory]
    [InlineData(S3ChecksumAlgorithm.Crc32)]
    [InlineData(S3ChecksumAlgorithm.Crc32C)]
    [InlineData(S3ChecksumAlgorithm.Crc64Nvme)]
    [InlineData(S3ChecksumAlgorithm.Sha1)]
    [InlineData(S3ChecksumAlgorithm.Sha256)]
    public void IncrementalAppends_MatchASingleAppend(S3ChecksumAlgorithm algorithm)
    {
        using var single = S3ChecksumCalculator.Create(algorithm);
        single.Append(CheckValue);

        using var incremental = S3ChecksumCalculator.Create(algorithm);
        incremental.Append(CheckValue.AsSpan(0, 4));
        incremental.Append(CheckValue.AsSpan(4, 3));
        incremental.Append(CheckValue.AsSpan(7));

        Assert.Equal(single.ToBase64(), incremental.ToBase64());
    }

    [Theory]
    [InlineData("CRC32", S3ChecksumAlgorithm.Crc32)]
    [InlineData("crc32c", S3ChecksumAlgorithm.Crc32C)]
    [InlineData("CRC64NVME", S3ChecksumAlgorithm.Crc64Nvme)]
    [InlineData("x-amz-checksum-sha1", S3ChecksumAlgorithm.Sha1)]
    [InlineData("X-Amz-Checksum-SHA256", S3ChecksumAlgorithm.Sha256)]
    public void TryParse_AcceptsNamesAndHeaderNames(string value, S3ChecksumAlgorithm expected)
    {
        Assert.True(S3Checksums.TryParse(value, out var algorithm));
        Assert.Equal(expected, algorithm);
    }

    [Theory]
    [InlineData("MD5")]
    [InlineData("x-amz-checksum-md5")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParse_RejectsUnknownAlgorithms(string? value)
        => Assert.False(S3Checksums.TryParse(value, out _));

    [Fact]
    public void HeaderName_UsesTheLowercaseTrailerSpelling()
    {
        Assert.Equal("x-amz-checksum-crc32", S3Checksums.HeaderName(S3ChecksumAlgorithm.Crc32));
        Assert.Equal("x-amz-checksum-crc32c", S3Checksums.HeaderName(S3ChecksumAlgorithm.Crc32C));
        Assert.Equal("x-amz-checksum-crc64nvme", S3Checksums.HeaderName(S3ChecksumAlgorithm.Crc64Nvme));
        Assert.Equal("x-amz-checksum-sha1", S3Checksums.HeaderName(S3ChecksumAlgorithm.Sha1));
        Assert.Equal("x-amz-checksum-sha256", S3Checksums.HeaderName(S3ChecksumAlgorithm.Sha256));
    }

    [Fact]
    public void TryParseTrailerList_FindsTheChecksumNameAmongOthers()
    {
        Assert.True(S3Checksums.TryParseTrailerList(
            "x-amz-meta-trace, x-amz-checksum-crc32c",
            out var trailerName,
            out var algorithm));

        Assert.Equal("x-amz-checksum-crc32c", trailerName);
        Assert.Equal(S3ChecksumAlgorithm.Crc32C, algorithm);

        Assert.False(S3Checksums.TryParseTrailerList("x-amz-meta-trace", out _, out _));
        Assert.False(S3Checksums.TryParseTrailerList(null, out _, out _));
    }
}
