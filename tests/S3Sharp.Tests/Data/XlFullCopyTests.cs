using System.Security.Cryptography;
using S3Sharp.Storage.Data;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Data;

/// <summary>
/// End-to-end checks of the data plane: a payload goes out to one file, its <c>xl.meta</c>
/// describes exactly those bytes, and the metadata row is committed only after both files exist.
/// </summary>
public sealed class XlFullCopyTests : IAsyncLifetime
{
    private const string BucketName = "photos";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-xlfullcopy-" + Guid.NewGuid().ToString("N"));

    private readonly string _storageRoot;
    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;
    private readonly XlManifestStore _manifests;
    private readonly XlObjectStore _objects;

    public XlFullCopyTests()
    {
        _storageRoot = _directory;
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });

        _manifests = new XlManifestStore(_storageRoot);
        _objects = new XlObjectStore(_storageRoot, _store);

        _store.CreateBucketAsync(
            new BucketRecord(BucketName, "owner-1", 1_764_000_000_000, BucketVersioning.Off, false))
            .GetAwaiter()
            .GetResult();
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _store.DisposeAsync();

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
                await Task.Delay(20);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(20);
            }
        }
    }

    /// <summary>
    /// The four sizes the acceptance criteria call out, including the empty object and a payload
    /// large enough to cross the 1 MiB copy buffer several times.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1024)]
    [InlineData(5 * 1024 * 1024)]
    public async Task PutThenGetReturnsTheExactPayload(int size)
    {
        var payload = CreatePayload(size);
        var expectedChecksum = Checksum(payload);

        var committed = await PutAsync("inspection/" + size + ".bin", payload);

        Assert.Equal(size, committed.Size);

        var manifest = _manifests.ReadManifest(BucketName, ObjectId(committed));
        Assert.Equal(size, manifest.ContentLength);
        Assert.Single(manifest.Parts);
        Assert.Equal(size, manifest.Parts[0].Size);
        Assert.Equal(expectedChecksum, manifest.Parts[0].ChecksumSha256);
        Assert.Equal(
            XlLayout.PayloadRelativePath(BucketName, ObjectId(committed)),
            manifest.Parts[0].PayloadPath);

        var payloadPath = Path.Combine(_storageRoot, manifest.Parts[0].PayloadPath);
        Assert.Equal(expectedChecksum, Checksum(File.ReadAllBytes(payloadPath)));

        await using var stream = await _objects.GetAsync(committed);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);

        Assert.Equal(payload, buffer.ToArray());
    }

    [Fact]
    public async Task DeleteRemovesTheObjectDirectoryAndThenReadFails()
    {
        var committed = await PutAsync("inspection/delete-me.jpg", CreatePayload(2048));
        var directory = Path.Combine(_storageRoot, committed.BlobPath!);
        Assert.True(Directory.Exists(directory));

        await _objects.DeleteAsync(committed);

        Assert.False(Directory.Exists(directory));
        await Assert.ThrowsAsync<XlObjectNotFoundException>(() => _objects.GetAsync(committed));
    }

    [Fact]
    public async Task DeletingAnObjectTwiceSucceeds()
    {
        var committed = await PutAsync("inspection/idempotent-delete.jpg", CreatePayload(16));

        await _objects.DeleteAsync(committed);
        await _objects.DeleteAsync(committed);
    }

    /// <summary>
    /// A commit failure must not leave the object's files behind: the caller may retry and would
    /// otherwise accumulate a payload and a manifest no metadata row points at.
    /// </summary>
    [Fact]
    public async Task MetadataCommitFailureLeavesNoPayloadOrManifest()
    {
        var record = BuildRecord("ghost", "key.bin", IsLatest: true);

        var failure = await Assert.ThrowsAsync<MetadataNotFoundException>(
            () => _objects.PutAsync(record, new MemoryStream(CreatePayload(256))));
        Assert.Contains("ghost", failure.Message);

        var bucketDirectory = Path.Combine(
            _storageRoot,
            XlLayout.ObjectsDirectoryName,
            XlLayout.BucketHash("ghost"));
        Assert.False(
            Directory.Exists(bucketDirectory) && Directory.EnumerateFileSystemEntries(bucketDirectory).Any(),
            "The failed write left an object directory behind.");

        Assert.Null(await _store.FindObjectAsync("ghost", "key.bin"));
    }

    [Fact]
    public void StartupRefusesADirectoryRegisteredToAnotherIdentity()
    {
        var store = new XlManifestStore(_storageRoot);
        store.WriteDiskFormat(new XlDiskFormat(
            XlManifestVersion.Current,
            "some-other-disk",
            0,
            DateTimeOffset.UtcNow));

        Assert.Throws<XlManifestException>(() => new XlObjectStore(_storageRoot, _store));
    }

    private async Task<ObjectRecord> PutAsync(string key, byte[] payload)
    {
        var record = BuildRecord(BucketName, key, IsLatest: true);
        return await _objects.PutAsync(record, new MemoryStream(payload));
    }

    private static ObjectRecord BuildRecord(string bucket, string key, bool IsLatest)
    {
        return new ObjectRecord(
            bucket,
            key,
            VersionId: "v-" + Guid.NewGuid().ToString("N"),
            IsLatest,
            IsDeleteMarker: false,
            Size: 0,
            ETag: "\"etag-" + Guid.NewGuid().ToString("N") + "\"",
            LastModifiedMs: 1_764_000_000_000,
            ContentType: "application/octet-stream",
            StorageClass: "STANDARD",
            MetadataJson: "{\"x-amz-meta-source\":\"test\"}",
            OwnerId: "owner-1",
            BlobPath: null);
    }

    private static string ObjectId(ObjectRecord record)
    {
        Assert.NotNull(record.BlobPath);
        return Path.GetFileName(record.BlobPath);
    }

    private static byte[] CreatePayload(int size)
    {
        var payload = new byte[size];
        new Random(size).NextBytes(payload);
        return payload;
    }

    private static string Checksum(byte[] payload)
    {
        return Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }
}
