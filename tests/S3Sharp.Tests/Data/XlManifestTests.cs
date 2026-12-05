using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using S3Sharp.Storage.Data;
using Xunit;

namespace S3Sharp.Tests.Data;

public sealed class XlManifestTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-xlmanifest-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(20);
            }
        }
    }

    [Fact]
    public void RoundTripsEveryFieldIncludingNonAsciiKey()
    {
        var store = new XlManifestStore(_directory);
        var expected = new XlObjectManifest(
            XlManifestVersion.Current,
            "photos",
            "相册/2026 春游/🐕.jpg",
            "v-1",
            "obj-0001",
            "\"9f86d081884c7d659a2feaa0c55ad015\"",
            4_194_304,
            "image/jpeg",
            1_764_000_000_123,
            IsDeleteMarker: false,
            new[]
            {
                new XlPartManifest(
                    1,
                    "part.01",
                    4_194_304,
                    "\"9f86d081884c7d659a2feaa0c55ad015\"",
                    "c2b5e4c0a5e1f4d4b4ff8b31b5a1e3d3a1f8b0c9d2e7f6a5b4c3d2e1f0a9b8c7",
                    Path.Combine("objects", "84a6dae4", "obj-0001", "data")),
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["x-amz-meta-来源"] = "大疆机场 🚁",
                ["x-amz-meta-camera"] = "M3TD",
                ["x-amz-meta-empty"] = string.Empty,
            },
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["project"] = "巡检",
                ["retention"] = "90d",
            },
            "max-age=3600",
            "attachment; filename=\"巡检.jpg\"");

        store.WriteManifest(expected);

        var actual = store.ReadManifest(expected.Bucket, expected.ObjectId);

        AssertManifestsEqual(expected, actual);
    }

    [Fact]
    public void RoundTripsTenThousandPartsAndALargeMetadataMap()
    {
        var store = new XlManifestStore(_directory);
        const int partCount = 10_000;

        var parts = new List<XlPartManifest>(partCount);
        for (var partNumber = 1; partNumber <= partCount; partNumber++)
        {
            parts.Add(new XlPartManifest(
                partNumber,
                "part." + partNumber.ToString("D5"),
                8 * 1024 * 1024,
                $"\"etag-{partNumber}\"",
                "checksum-" + partNumber,
                XlLayout.PartPayloadRelativePath("logs", "obj-big", partNumber)));
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < 2_000; index++)
        {
            metadata["x-amz-meta-field-" + index] = new string((char)('a' + index % 26), 2_048);
        }

        var expected = new XlObjectManifest(
            XlManifestVersion.Current,
            "logs",
            "fleet/2026/12/05/telemetry.bin",
            "v-big",
            "obj-big",
            "\"multipart-etag-10000\"",
            (long)partCount * 8 * 1024 * 1024,
            "application/octet-stream",
            1_764_000_000_000,
            IsDeleteMarker: false,
            parts,
            metadata,
            new Dictionary<string, string>(StringComparer.Ordinal),
            CacheControl: null,
            ContentDisposition: null);

        store.WriteManifest(expected);
        var actual = store.ReadManifest(expected.Bucket, expected.ObjectId);

        Assert.Equal(partCount, actual.Parts.Count);
        Assert.Equal(2_000, actual.Metadata.Count);
        Assert.Equal(partCount, actual.Parts[^1].PartNumber);
        Assert.Equal("part.10000", actual.Parts[^1].Name);
        Assert.Equal(metadata["x-amz-meta-field-1999"], actual.Metadata["x-amz-meta-field-1999"]);
        Assert.Null(actual.CacheControl);
        Assert.Null(actual.ContentDisposition);
        Assert.Equal(expected.ContentLength, actual.ContentLength);
        Assert.Equal(expected.ETag, actual.ETag);
    }

    /// <summary>
    /// A writer keeps replacing the manifest while readers hammer it. Every read must return one of
    /// the two complete documents; a half-written or missing file is a failure.
    /// </summary>
    [Fact]
    public async Task ReadersNeverObserveAPartialDocumentDuringReplacement()
    {
        var store = new XlManifestStore(_directory);
        var first = BuildVersionedManifest("version-a", 1_024);
        var second = BuildVersionedManifest("version-b", 2_048);
        store.WriteManifest(first);

        using var stop = new CancellationTokenSource();
        var failures = new ConcurrentQueue<string>();
        var reads = 0;

        var readers = new List<Task>(100);
        for (var reader = 0; reader < 100; reader++)
        {
            readers.Add(Task.Run(
                () =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        try
                        {
                            var manifest = store.ReadManifest(first.Bucket, first.ObjectId);
                            if (manifest.VersionId != first.VersionId && manifest.VersionId != second.VersionId)
                            {
                                failures.Enqueue($"Unexpected version '{manifest.VersionId}'.");
                            }

                            Interlocked.Increment(ref reads);
                        }
                        catch (Exception exception)
                        {
                            failures.Enqueue(exception.GetType().Name + ": " + exception.Message);
                        }
                    }
                },
                CancellationToken.None));
        }

        // Keep replacing until the readers have actually observed the file a few times: a fixed
        // number of replacements can finish before any reader thread is scheduled, especially on a
        // loaded machine, which would make the assertions below meaningless.
        for (var replacement = 0; replacement < 20_000; replacement++)
        {
            if (replacement >= 100 && Volatile.Read(ref reads) >= 100)
            {
                break;
            }

            store.WriteManifest((replacement & 1) == 0 ? second : first);
        }

        stop.Cancel();
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromMinutes(1));

        Assert.Empty(failures);
        Assert.True(reads >= 100, $"Only {reads} reads completed.");
    }

    [Fact]
    public void TruncatedJsonIsRejected()
    {
        var json = XlManifestStore.Serialize(BuildVersionedManifest("version-a", 16));
        var truncated = json.AsSpan(0, json.Length / 2).ToArray();

        var failure = Assert.Throws<XlManifestException>(() => XlManifestStore.Deserialize(truncated));
        Assert.Contains("not valid JSON", failure.Message);
    }

    [Fact]
    public void GarbageIsRejected()
    {
        var garbage = Encoding.UTF8.GetBytes("\u0000\u0001not a manifest at all\u00ff");

        Assert.Throws<XlManifestException>(() => XlManifestStore.Deserialize(garbage));
    }

    [Fact]
    public void NewerFormatVersionIsRejected()
    {
        var json = XlManifestStore.Serialize(BuildVersionedManifest("version-a", 16));
        var upgraded = Encoding.UTF8.GetString(json).Replace(
            "\"FormatVersion\":1",
            "\"FormatVersion\":99",
            StringComparison.Ordinal);

        var failure = Assert.Throws<XlManifestException>(
            () => XlManifestStore.Deserialize(Encoding.UTF8.GetBytes(upgraded)));
        Assert.Contains("99", failure.Message);
    }

    [Fact]
    public void MissingRequiredFieldIsRejected()
    {
        var json = Encoding.UTF8.GetString(
            XlManifestStore.Serialize(BuildVersionedManifest("version-a", 16)));
        var broken = json.Replace(
            "\"ObjectId\":\"obj-1\",",
            string.Empty,
            StringComparison.Ordinal);

        Assert.Throws<XlManifestException>(
            () => XlManifestStore.Deserialize(Encoding.UTF8.GetBytes(broken)));
    }

    [Fact]
    public void MissingManifestIsReported()
    {
        var store = new XlManifestStore(_directory);

        Assert.ThrowsAny<IOException>(() => store.ReadManifest("photos", "not-there"));
    }

    [Fact]
    public void AtomicWriteLeavesNoTemporaryFilesBehind()
    {
        var store = new XlManifestStore(_directory);
        var manifest = BuildVersionedManifest("version-a", 16);

        store.WriteManifest(manifest);
        store.WriteManifest(manifest);
        store.WriteManifest(manifest with { VersionId = "version-b" });

        var objectDirectory = Path.Combine(
            _directory,
            XlLayout.ObjectRelativePath(manifest.Bucket, manifest.ObjectId));
        var files = Directory.GetFiles(objectDirectory);

        Assert.Equal(new[] { XlLayout.ManifestFileName }, files.Select(Path.GetFileName));
    }

    /// <summary>
    /// Anchors the layout to the reference implementation: the hash is over the UTF-8 bucket name,
    /// the first four bytes in lowercase hex, <c>NN</c> is zero padded, and the separators are the
    /// platform's.
    /// </summary>
    [Fact]
    public void LayoutMatchesTheReferenceImplementation()
    {
        Assert.Equal("84a6dae4", XlLayout.BucketHash("photos"));
        Assert.Equal("1d64d25c", XlLayout.BucketHash("dji-flight-logs"));
        Assert.Equal(
            "84a6dae4",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("photos")), 0, 4).ToLowerInvariant());

        Assert.Equal(
            Path.Combine("objects", "84a6dae4", "obj-0001", "xl.meta"),
            XlLayout.ManifestRelativePath("photos", "obj-0001"));
        Assert.Equal(
            Path.Combine("objects", "84a6dae4", "obj-0001", "data"),
            XlLayout.PayloadRelativePath("photos", "obj-0001"));
        Assert.Equal(
            Path.Combine("objects", "84a6dae4", "obj-0001", "part.03", "data"),
            XlLayout.PartPayloadRelativePath("photos", "obj-0001", 3));
    }

    [Fact]
    public void DiskFormatIsWrittenOnceAndThenReused()
    {
        var store = new XlManifestStore(_directory);

        var created = store.EnsureDiskFormat("data", 3);
        var reopened = store.EnsureDiskFormat("data", 3);

        Assert.Equal(XlManifestVersion.Current, created.FormatVersion);
        Assert.Equal("data", created.DiskId);
        Assert.Equal(3, created.SetIndex);
        Assert.Equal(created, reopened);
        Assert.Equal(created, store.ReadDiskFormat());
        Assert.True(File.Exists(Path.Combine(_directory, XlLayout.DiskFormatFileName)));
    }

    [Fact]
    public void DiskRegisteredToAnotherIdentityIsRefused()
    {
        var store = new XlManifestStore(_directory);
        store.EnsureDiskFormat("data", 0);

        Assert.Throws<XlManifestException>(() => store.EnsureDiskFormat("other", 0));
        Assert.Throws<XlManifestException>(() => store.EnsureDiskFormat("data", 1));
    }

    [Fact]
    public void UnknownDiskFormatVersionIsRefused()
    {
        var store = new XlManifestStore(_directory);
        Directory.CreateDirectory(_directory);
        XlManifestStore.WriteAtomically(
            Path.Combine(_directory, XlLayout.DiskFormatFileName),
            Encoding.UTF8.GetBytes(
                """{"FormatVersion":99,"DiskId":"data","SetIndex":0,"CreatedAt":"2026-12-05T00:00:00+00:00"}"""));

        Assert.Throws<XlManifestException>(() => store.ReadDiskFormat());
    }

    private static XlObjectManifest BuildVersionedManifest(string versionId, int contentLength)
    {
        return new XlObjectManifest(
            XlManifestVersion.Current,
            "photos",
            "inspection/" + versionId + ".jpg",
            versionId,
            "obj-1",
            $"\"etag-{versionId}\"",
            contentLength,
            "image/jpeg",
            1_764_000_000_000,
            IsDeleteMarker: false,
            new[]
            {
                new XlPartManifest(
                    1,
                    "part.01",
                    contentLength,
                    $"\"etag-{versionId}\"",
                    "checksum-" + versionId,
                    XlLayout.PayloadRelativePath("photos", "obj-1")),
            },
            new Dictionary<string, string>(StringComparer.Ordinal) { ["source"] = versionId },
            new Dictionary<string, string>(StringComparer.Ordinal),
            CacheControl: null,
            ContentDisposition: null);
    }

    private static void AssertManifestsEqual(XlObjectManifest expected, XlObjectManifest actual)
    {
        Assert.Equal(expected.FormatVersion, actual.FormatVersion);
        Assert.Equal(expected.Bucket, actual.Bucket);
        Assert.Equal(expected.Key, actual.Key);
        Assert.Equal(expected.VersionId, actual.VersionId);
        Assert.Equal(expected.ObjectId, actual.ObjectId);
        Assert.Equal(expected.ETag, actual.ETag);
        Assert.Equal(expected.ContentLength, actual.ContentLength);
        Assert.Equal(expected.ContentType, actual.ContentType);
        Assert.Equal(expected.LastModifiedMs, actual.LastModifiedMs);
        Assert.Equal(expected.IsDeleteMarker, actual.IsDeleteMarker);
        Assert.Equal(expected.CacheControl, actual.CacheControl);
        Assert.Equal(expected.ContentDisposition, actual.ContentDisposition);

        AssertMapEqual(expected.Metadata, actual.Metadata);
        AssertMapEqual(expected.Tags, actual.Tags);

        Assert.Equal(expected.Parts.Count, actual.Parts.Count);
        for (var index = 0; index < expected.Parts.Count; index++)
        {
            var expectedPart = expected.Parts[index];
            var actualPart = actual.Parts[index];

            Assert.Equal(expectedPart.PartNumber, actualPart.PartNumber);
            Assert.Equal(expectedPart.Name, actualPart.Name);
            Assert.Equal(expectedPart.Size, actualPart.Size);
            Assert.Equal(expectedPart.ETag, actualPart.ETag);
            Assert.Equal(expectedPart.ChecksumSha256, actualPart.ChecksumSha256);
            Assert.Equal(expectedPart.PayloadPath, actualPart.PayloadPath);
        }
    }

    private static void AssertMapEqual(
        IReadOnlyDictionary<string, string> expected,
        IReadOnlyDictionary<string, string> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var pair in expected)
        {
            Assert.True(actual.TryGetValue(pair.Key, out var value), $"Missing key '{pair.Key}'.");
            Assert.Equal(pair.Value, value);
        }
    }
}
