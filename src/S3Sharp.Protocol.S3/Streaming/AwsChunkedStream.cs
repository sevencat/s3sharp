using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using S3Sharp.Protocol.S3.Integrity;
using S3Sharp.Protocol.S3.Serialization;
using S3Sharp.Protocol.S3.Signing;

namespace S3Sharp.Protocol.S3.Streaming;

/// <summary>
/// Decodes an <c>aws-chunked</c> request body, verifying the chunk signature chain and the
/// trailing-header block as it goes.
/// </summary>
/// <remarks>
/// AWS SDKs upload object content as
/// <c>&lt;hex-size&gt;;chunk-signature=&lt;sig&gt;\r\n&lt;payload&gt;\r\n</c> frames terminated by a
/// zero-length frame plus an optional trailing-header block. Without decoding, those frame headers
/// would be stored as object content.
/// </remarks>
public sealed class AwsChunkedStream : Stream
{
    private const string ChunkSignatureParameter = "chunk-signature=";
    private const string TrailerSignatureHeader = "x-amz-trailer-signature";
    private const string ChunkAlgorithm = "AWS4-HMAC-SHA256-PAYLOAD";
    private const string TrailerAlgorithm = "AWS4-HMAC-SHA256-TRAILER";
    private const int MaxHeaderLength = 8 * 1024;
    private const int MaxChunkSize = 16 * 1024 * 1024;

    private static readonly string EmptyPayloadHash =
        Convert.ToHexString(SHA256.HashData(ReadOnlySpan<byte>.Empty)).ToLowerInvariant();

    private readonly Stream _inner;
    private readonly AwsChunkedPayloadType _payloadType;
    private readonly AwsChunkedSignature? _signature;
    private readonly long? _expectedDecodedLength;
    private readonly string[] _allowedTrailers;
    private readonly HashSet<string> _allowedTrailerSet;
    private readonly S3ChecksumCalculator? _checksum;
    private readonly byte[] _buffer;
    private readonly int _bufferCapacity;
    private readonly Dictionary<string, string> _trailers = new(StringComparer.OrdinalIgnoreCase);
    private readonly IncrementalHash? _chunkHash;

    private int _bufferStart;
    private int _bufferEnd;
    private long _chunkRemaining;
    private string? _chunkSignature;
    private string? _previousSignature;
    private long _decodedLength;
    private bool _finished;
    private bool _disposed;
    private AwsChunkedException? _failure;

    /// <param name="inner">The framed request body.</param>
    /// <param name="payloadType">The shape announced by <c>x-amz-content-sha256</c>.</param>
    /// <param name="signature">
    /// The seed signature and signing key. Required for the signed payload types and ignored
    /// otherwise.
    /// </param>
    /// <param name="expectedDecodedLength">
    /// The payload size the client declared through <c>x-amz-decoded-content-length</c>. When
    /// supplied, a body that decodes to a different size is rejected instead of being stored
    /// truncated: a connection that drops on a frame boundary otherwise looks like a clean end of
    /// stream.
    /// </param>
    /// <param name="allowedTrailers">
    /// The names declared through <c>x-amz-trailer</c>. Required for the trailer payload types;
    /// undeclared trailers and declared-but-absent trailers are both rejected.
    /// </param>
    /// <param name="checksumAlgorithm">
    /// When supplied, the decoded payload's checksum is computed and compared with the matching
    /// trailer value.
    /// </param>
    /// <param name="bufferSize">Size of the internal read buffer.</param>
    public AwsChunkedStream(
        Stream inner,
        AwsChunkedPayloadType payloadType,
        AwsChunkedSignature? signature = null,
        long? expectedDecodedLength = null,
        IEnumerable<string>? allowedTrailers = null,
        S3ChecksumAlgorithm? checksumAlgorithm = null,
        int bufferSize = 16 * 1024)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _payloadType = payloadType ?? throw new ArgumentNullException(nameof(payloadType));

        if (_payloadType.IsSigned && signature is null)
        {
            throw new ArgumentException("A signed aws-chunked payload needs a signature context.", nameof(signature));
        }

        if (_payloadType.HasTrailers && allowedTrailers is null)
        {
            throw new ArgumentException(
                "A trailer-bearing aws-chunked payload needs the names declared in x-amz-trailer.",
                nameof(allowedTrailers));
        }

        _signature = signature;
        _expectedDecodedLength = expectedDecodedLength;
        _previousSignature = signature?.SeedSignature;

        _allowedTrailers = (allowedTrailers ?? Array.Empty<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .ToArray();
        _allowedTrailerSet = new HashSet<string>(_allowedTrailers, StringComparer.OrdinalIgnoreCase);

        _checksum = checksumAlgorithm is { } algorithm
            ? S3ChecksumCalculator.Create(algorithm)
            : null;

        _bufferCapacity = Math.Max(bufferSize, 1024);
        _buffer = ArrayPool<byte>.Shared.Rent(_bufferCapacity);
        _chunkHash = _payloadType.IsSigned ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
    }

    /// <summary>Total number of payload bytes produced so far.</summary>
    public long DecodedLength => _decodedLength;

    /// <summary>
    /// Trailing headers that followed the terminating frame. Complete only once the stream returns
    /// end of stream.
    /// </summary>
    public IReadOnlyDictionary<string, string> Trailers => _trailers;

    /// <summary>The base64 checksum of the decoded payload, when a checksum algorithm was supplied.</summary>
    public string? ComputedChecksum { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(new Memory<byte>(buffer, offset, count), CancellationToken.None)
            .AsTask()
            .GetAwaiter()
            .GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfFailed();

        if (buffer.Length == 0)
        {
            return 0;
        }

        try
        {
            while (true)
            {
                if (_finished)
                {
                    return 0;
                }

                if (_chunkRemaining == 0)
                {
                    if (!await BeginChunkAsync(cancellationToken))
                    {
                        return 0;
                    }

                    continue;
                }

                if (!await EnsureBufferedAsync(1, cancellationToken))
                {
                    throw Incomplete("The aws-chunked body ended inside a chunk payload.");
                }

                var available = (int)Math.Min(
                    Math.Min(buffer.Length, _bufferEnd - _bufferStart),
                    _chunkRemaining);

                var data = _buffer.AsMemory(_bufferStart, available);
                data.CopyTo(buffer);
                _chunkHash?.AppendData(data.Span);
                _checksum?.Append(data.Span);

                _bufferStart += available;
                _chunkRemaining -= available;
                _decodedLength += available;

                if (_chunkRemaining == 0)
                {
                    VerifyChunkSignature();
                    await ConsumeCrlfAsync(cancellationToken);
                }

                return available;
            }
        }
        catch (AwsChunkedException failure)
        {
            _failure = failure;
            throw;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>Returns true when <c>x-amz-content-sha256</c> announces a framed payload.</summary>
    public static bool IsAwsChunked(string? payloadHash)
        => AwsChunkedPayloadType.TryParse(payloadHash, out _);

    /// <summary>Parses <c>x-amz-decoded-content-length</c>, returning null when absent or malformed.</summary>
    public static long? ParseDecodedContentLength(string? value)
        => long.TryParse(value, out var parsed) && parsed >= 0 ? parsed : null;

    /// <summary>
    /// Parses the comma-separated names in <c>x-amz-trailer</c>, or returns an empty list when the
    /// header is absent.
    /// </summary>
    public static IReadOnlyList<string> ParseTrailerNames(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Array.Empty<string>();
        }

        return value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _chunkHash?.Dispose();
            _checksum?.Dispose();
            ArrayPool<byte>.Shared.Return(_buffer);
        }

        base.Dispose(disposing);
    }

    private async ValueTask<bool> BeginChunkAsync(CancellationToken cancellationToken)
    {
        var header = await ReadLineAsync(cancellationToken)
            ?? throw Incomplete("The aws-chunked body ended before the terminating chunk.");

        if (header.Length == 0)
        {
            throw Invalid("The aws-chunked body contains an empty chunk header.");
        }

        var sizeText = header;
        string? signature = null;
        var separator = header.IndexOf(';');
        if (separator >= 0)
        {
            sizeText = header[..separator];
            var extension = header[(separator + 1)..].Trim();
            if (extension.Length > 0)
            {
                if (!extension.StartsWith(ChunkSignatureParameter, StringComparison.Ordinal))
                {
                    throw Invalid("The aws-chunked chunk header carries an unknown extension.");
                }

                signature = extension[ChunkSignatureParameter.Length..].Trim();
                if (!IsSignature(signature))
                {
                    throw Invalid("The aws-chunked chunk signature is malformed.");
                }
            }
        }

        if (_payloadType.IsSigned && signature is null)
        {
            throw Invalid("The aws-chunked chunk header is missing its chunk-signature.");
        }

        if (!TryParseChunkSize(sizeText, out var size) || size > MaxChunkSize)
        {
            throw Invalid("The aws-chunked chunk size is malformed.");
        }

        if (size == 0)
        {
            _chunkSignature = signature;
            VerifyChunkSignature();

            if (_payloadType.HasTrailers)
            {
                await ReadTrailersAsync(cancellationToken);
            }
            else
            {
                var terminator = await ReadLineAsync(cancellationToken);
                if (terminator is null || terminator.Length != 0)
                {
                    throw Invalid("The aws-chunked body has data after the terminating chunk.");
                }
            }

            Finish();
            return false;
        }

        if (_expectedDecodedLength is { } expected && _decodedLength + size > expected)
        {
            throw Incomplete(
                $"The aws-chunked body declares {size} more bytes than x-amz-decoded-content-length ({expected}).");
        }

        _chunkRemaining = size;
        _chunkSignature = signature;
        return true;
    }

    private void VerifyChunkSignature()
    {
        if (!_payloadType.IsSigned)
        {
            return;
        }

        var chunkHash = Convert.ToHexString(_chunkHash!.GetHashAndReset()).ToLowerInvariant();
        var stringToSign =
            $"{ChunkAlgorithm}\n{_signature!.Timestamp}\n{_signature.ScopeValue}\n" +
            $"{_previousSignature}\n{EmptyPayloadHash}\n{chunkHash}";

        var computed = SigV4SigningKey.ComputeSignature(_signature.SigningKey, stringToSign);
        if (!FixedTimeEquals(computed, _chunkSignature!))
        {
            throw SignatureMismatch("The aws-chunked chunk signature does not match.");
        }

        _previousSignature = computed;
    }

    private async ValueTask ReadTrailersAsync(CancellationToken cancellationToken)
    {
        var block = new List<byte>(256);
        string? trailerSignature = null;

        while (true)
        {
            var line = await ReadLineAsync(cancellationToken)
                ?? throw Incomplete("The aws-chunked body ended inside the trailing headers.");

            if (line.Length == 0)
            {
                break;
            }

            if (line.StartsWith(TrailerSignatureHeader + ":", StringComparison.OrdinalIgnoreCase))
            {
                if (!_payloadType.IsSigned)
                {
                    throw Invalid("An unsigned aws-chunked body must not carry a trailer signature.");
                }

                if (trailerSignature is not null)
                {
                    throw Invalid("The aws-chunked body carries more than one trailer signature.");
                }

                trailerSignature = line[(TrailerSignatureHeader.Length + 1)..].Trim();
                if (!IsSignature(trailerSignature))
                {
                    throw Invalid("The aws-chunked trailer signature is malformed.");
                }

                continue;
            }

            if (trailerSignature is not null)
            {
                throw Invalid("A trailing header follows the x-amz-trailer-signature line.");
            }

            block.AddRange(Encoding.Latin1.GetBytes(line));
            block.Add((byte)'\n');
        }

        if (_payloadType.IsSigned && trailerSignature is null)
        {
            throw Incomplete("The aws-chunked body is missing the x-amz-trailer-signature trailer.");
        }

        var canonical = block.ToArray();
        if (trailerSignature is not null)
        {
            VerifyTrailerSignature(canonical, trailerSignature);
        }

        ParseTrailers(canonical);
        ValidateChecksum();
    }

    private void VerifyTrailerSignature(ReadOnlySpan<byte> canonical, string provided)
    {
        var trailerHash = Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant();
        var stringToSign =
            $"{TrailerAlgorithm}\n{_signature!.Timestamp}\n{_signature.ScopeValue}\n" +
            $"{_previousSignature}\n{trailerHash}";

        var computed = SigV4SigningKey.ComputeSignature(_signature.SigningKey, stringToSign);
        if (!FixedTimeEquals(computed, provided))
        {
            throw SignatureMismatch("The aws-chunked trailer signature does not match.");
        }
    }

    private void ParseTrailers(byte[] block)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = Encoding.Latin1.GetString(block);

        foreach (var rawLine in text.Split('\n'))
        {
            if (rawLine.Length == 0)
            {
                continue;
            }

            var separator = rawLine.IndexOf(':');
            if (separator <= 0)
            {
                throw Invalid("An aws-chunked trailing header is malformed.");
            }

            var name = rawLine[..separator].Trim();
            var value = rawLine[(separator + 1)..].Trim();

            if (!_allowedTrailerSet.Contains(name))
            {
                throw Invalid($"The aws-chunked trailer '{name}' was not declared in x-amz-trailer.");
            }

            if (!seen.Add(name))
            {
                throw Invalid($"The aws-chunked trailer '{name}' was sent more than once.");
            }

            _trailers[name] = value;
        }

        foreach (var name in _allowedTrailers)
        {
            if (!seen.Contains(name))
            {
                throw Incomplete($"The aws-chunked trailer '{name}' declared in x-amz-trailer is missing.");
            }
        }
    }

    private void ValidateChecksum()
    {
        if (_checksum is null)
        {
            return;
        }

        ComputedChecksum ??= _checksum.ToBase64();

        if (!_trailers.TryGetValue(_checksum.HeaderName, out var declared))
        {
            throw Incomplete(
                $"The aws-chunked body declares {_checksum.HeaderName} but no such trailer arrived.");
        }

        if (!FixedTimeEquals(ComputedChecksum, declared))
        {
            throw BadDigest(
                $"The {_checksum.HeaderName} trailer does not match the decoded payload.");
        }
    }

    private void Finish()
    {
        if (_checksum is not null)
        {
            ComputedChecksum ??= _checksum.ToBase64();
        }

        if (_expectedDecodedLength is { } expected && _decodedLength != expected)
        {
            throw Incomplete(
                $"The aws-chunked body decoded to {_decodedLength} bytes but x-amz-decoded-content-length declared {expected}.");
        }

        _finished = true;
    }

    private static bool TryParseChunkSize(string text, out long size)
    {
        size = 0;
        var value = text.Trim();
        if (value.Length is 0 or > 16)
        {
            return false;
        }

        foreach (var ch in value)
        {
            var digit = HexValue(ch);
            if (digit < 0)
            {
                return false;
            }

            size = (size << 4) | (uint)digit;
            if (size < 0)
            {
                return false;
            }
        }

        return true;
    }

    private static int HexValue(char value) => value switch
    {
        >= '0' and <= '9' => value - '0',
        >= 'a' and <= 'f' => value - 'a' + 10,
        >= 'A' and <= 'F' => value - 'A' + 10,
        _ => -1
    };

    private static bool IsSignature(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (HexValue(ch) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        if (expected.Length != actual.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(actual));
    }

    private async ValueTask ConsumeCrlfAsync(CancellationToken cancellationToken)
    {
        if (!await EnsureBufferedAsync(1, cancellationToken) || _buffer[_bufferStart] != (byte)'\r')
        {
            throw Invalid("A chunk payload is not followed by CRLF.");
        }

        _bufferStart++;
        if (!await EnsureBufferedAsync(1, cancellationToken) || _buffer[_bufferStart] != (byte)'\n')
        {
            throw Invalid("A chunk payload is not followed by CRLF.");
        }

        _bufferStart++;
    }

    private async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = new List<byte>(128);
        while (true)
        {
            if (!await EnsureBufferedAsync(1, cancellationToken))
            {
                if (line.Count == 0)
                {
                    return null;
                }

                throw Incomplete("The aws-chunked body ended in the middle of a header line.");
            }

            var current = _buffer[_bufferStart++];
            if (current == (byte)'\n')
            {
                return Encoding.Latin1.GetString(line.ToArray());
            }

            if (current == (byte)'\r')
            {
                continue;
            }

            if (line.Count >= MaxHeaderLength)
            {
                throw Invalid("An aws-chunked header line is too long.");
            }

            line.Add(current);
        }
    }

    private async ValueTask<bool> EnsureBufferedAsync(int minimumBytes, CancellationToken cancellationToken)
    {
        while (_bufferEnd - _bufferStart < minimumBytes)
        {
            if (_bufferStart > 0)
            {
                var remaining = _bufferEnd - _bufferStart;
                if (remaining > 0)
                {
                    Array.Copy(_buffer, _bufferStart, _buffer, 0, remaining);
                }

                _bufferStart = 0;
                _bufferEnd = remaining;
            }

            var read = await _inner.ReadAsync(
                _buffer.AsMemory(_bufferEnd, _bufferCapacity - _bufferEnd),
                cancellationToken);

            if (read == 0)
            {
                return _bufferEnd - _bufferStart >= minimumBytes;
            }

            _bufferEnd += read;
        }

        return true;
    }

    private void ThrowIfFailed()
    {
        if (_failure is not null)
        {
            throw new AwsChunkedException(_failure.ErrorCode, _failure.Message);
        }
    }

    private static AwsChunkedException Invalid(string message)
        => new(S3ErrorCodes.InvalidRequest, message);

    private static AwsChunkedException Incomplete(string message)
        => new(S3ErrorCodes.IncompleteBody, message);

    private static AwsChunkedException BadDigest(string message)
        => new(S3ErrorCodes.BadDigest, message);

    private static AwsChunkedException SignatureMismatch(string message)
        => new(S3ErrorCodes.SignatureDoesNotMatch, message);
}
