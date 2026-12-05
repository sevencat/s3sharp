using System.Globalization;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Metadata;

public sealed class MetadataObjectsTests : IDisposable
{
    private const string BucketName = "photos";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-metadataobjects-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;

    public MetadataObjectsTests()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });
    }

    public void Dispose()
    {
        _store.DisposeAsync().AsTask().GetAwaiter().GetResult();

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
    public async Task CreateBucket_RoundTripsEveryField()
    {
        var expected = new BucketRecord("archive", "owner-1", 123456789L, BucketVersioning.Suspended, true);

        await _store.CreateBucketAsync(expected);

        Assert.Equal(expected, await _store.FindBucketAsync("archive"));
    }

    [Fact]
    public async Task CreateBucket_RejectsADuplicateName()
    {
        await CreateBucketAsync("duplicate");

        await Assert.ThrowsAsync<MetadataConflictException>(
            () => _store.CreateBucketAsync(
                new BucketRecord("duplicate", "someone-else", 1L, BucketVersioning.Off, false)));

        var bucket = await _store.FindBucketAsync("duplicate");
        Assert.NotNull(bucket);
        Assert.Equal("owner", bucket.OwnerId);
    }

    [Fact]
    public async Task ListBuckets_OrdersByNameBytes()
    {
        await CreateBucketAsync("b");
        await CreateBucketAsync("a");
        await CreateBucketAsync("B");

        var names = (await _store.ListBucketsAsync()).Select(bucket => bucket.Name);

        Assert.Equal(new[] { "B", "a", "b" }, names);
    }

    [Fact]
    public async Task DeleteBucket_RejectsANonEmptyBucket()
    {
        await CreateBucketAsync(BucketName);
        await _store.PutObjectAsync(NewObject("kept.txt"));

        await Assert.ThrowsAsync<MetadataConflictException>(() => _store.DeleteBucketAsync(BucketName));

        Assert.NotNull(await _store.FindBucketAsync(BucketName));

        Assert.True(await _store.DeleteObjectVersionAsync(BucketName, "kept.txt", "v1"));
        await _store.DeleteBucketAsync(BucketName);
        Assert.Null(await _store.FindBucketAsync(BucketName));
    }

    [Fact]
    public async Task DeleteBucket_RejectsAnUnknownBucket()
    {
        await Assert.ThrowsAsync<MetadataNotFoundException>(() => _store.DeleteBucketAsync("missing"));
    }

    [Fact]
    public async Task PutObject_ReplacesTheLatestMarker()
    {
        await CreateBucketAsync();
        await _store.PutObjectAsync(NewObject("doc", versionId: "v1", lastModifiedMs: 1000));
        await _store.PutObjectAsync(NewObject("doc", versionId: "v2", lastModifiedMs: 2000));

        var first = await _store.FindObjectAsync(BucketName, "doc", "v1");
        Assert.NotNull(first);
        Assert.False(first.IsLatest);

        var current = await _store.FindObjectAsync(BucketName, "doc");
        Assert.NotNull(current);
        Assert.Equal("v2", current.VersionId);
        Assert.True(current.IsLatest);
        Assert.Equal(1L, ScalarLong("SELECT count(*) FROM object WHERE is_latest = 1"));
    }

    [Fact]
    public async Task PutObject_RejectsAnUnknownBucket()
    {
        await Assert.ThrowsAsync<MetadataNotFoundException>(
            () => _store.PutObjectAsync(NewObject("orphan")));
    }

    [Fact]
    public async Task FindObject_ReturnsNullForAMissingKey()
    {
        await CreateBucketAsync();

        Assert.Null(await _store.FindObjectAsync(BucketName, "absent"));
    }

    [Fact]
    public async Task DeleteLatestVersion_PromotesThePreviousVersion()
    {
        await CreateBucketAsync();
        await _store.PutObjectAsync(NewObject("doc", versionId: "v1", lastModifiedMs: 1000));
        await _store.PutObjectAsync(NewObject("doc", versionId: "v2", lastModifiedMs: 2000));

        Assert.True(await _store.DeleteObjectVersionAsync(BucketName, "doc", "v2"));

        var current = await _store.FindObjectAsync(BucketName, "doc");
        Assert.NotNull(current);
        Assert.Equal("v1", current.VersionId);
        Assert.True(current.IsLatest);

        Assert.True(await _store.DeleteObjectVersionAsync(BucketName, "doc", "v1"));
        Assert.Null(await _store.FindObjectAsync(BucketName, "doc"));
        Assert.Equal(0L, ScalarLong("SELECT count(*) FROM object"));
    }

    [Fact]
    public async Task DeleteNonLatestVersion_LeavesTheLatestVersionAlone()
    {
        await CreateBucketAsync();
        await _store.PutObjectAsync(NewObject("doc", versionId: "v1", lastModifiedMs: 1000));
        await _store.PutObjectAsync(NewObject("doc", versionId: "v2", lastModifiedMs: 2000));

        Assert.True(await _store.DeleteObjectVersionAsync(BucketName, "doc", "v1"));

        var current = await _store.FindObjectAsync(BucketName, "doc");
        Assert.NotNull(current);
        Assert.Equal("v2", current.VersionId);
        Assert.True(current.IsLatest);
    }

    [Fact]
    public async Task DeleteObjectVersion_ReportsAMissingVersion()
    {
        await CreateBucketAsync();

        Assert.False(await _store.DeleteObjectVersionAsync(BucketName, "doc", "v9"));
    }

    [Fact]
    public async Task ListObjects_FoldsCommonPrefixes()
    {
        await CreateBucketAsync();
        await PutAllAsync(
            "photos/2024/a.jpg",
            "photos/2024/b.jpg",
            "photos/2025/c.jpg",
            "photos/cover.jpg",
            "readme.txt");

        var page = await _store.ListObjectsAsync(
            BucketName,
            new ListObjectsOptions { Prefix = "photos/", Delimiter = "/" });

        Assert.Equal(new[] { "photos/cover.jpg" }, page.Objects.Select(record => record.Key));
        Assert.Equal(new[] { "photos/2024/", "photos/2025/" }, page.CommonPrefixes);
        Assert.False(page.IsTruncated);
        Assert.Null(page.NextContinuationToken);
    }

    [Fact]
    public async Task ListObjectsV1_ResumesFromItsOwnMarkerOrAPlainKey()
    {
        await CreateBucketAsync();
        await PutAllAsync("a/1", "a/2", "b/1", "root");

        var first = await _store.ListObjectsV1Async(
            BucketName,
            prefix: null,
            delimiter: "/",
            maxKeys: 1,
            marker: null);

        Assert.Equal(new[] { "a/" }, first.CommonPrefixes);
        Assert.True(first.IsTruncated);
        Assert.NotNull(first.NextContinuationToken);

        // The marker it handed back resumes past the whole prefix instead of
        // repeating it, which a plain key comparison would do.
        var second = await _store.ListObjectsV1Async(
            BucketName,
            prefix: null,
            delimiter: "/",
            maxKeys: 1,
            marker: first.NextContinuationToken);

        Assert.Equal(new[] { "b/" }, second.CommonPrefixes);

        // A marker the caller picked is still treated as a key.
        var fromKey = await _store.ListObjectsV1Async(
            BucketName,
            prefix: null,
            delimiter: null,
            maxKeys: 10,
            marker: "a/2");

        Assert.Equal(new[] { "b/1", "root" }, fromKey.Objects.Select(record => record.Key));
    }

    [Fact]
    public async Task ListObjects_OrdersKeysByUtf8Bytes()
    {
        await CreateBucketAsync();
        await PutAllAsync("😀", "猫", "é", "b", "aa", "a/b", "a b", "a", "B");

        var page = await _store.ListObjectsAsync(BucketName);

        Assert.Equal(
            new[] { "B", "a", "a b", "a/b", "aa", "b", "é", "猫", "😀" },
            page.Objects.Select(record => record.Key));
    }

    [Fact]
    public async Task ListObjects_SkipsDeleteMarkers()
    {
        await CreateBucketAsync();
        await _store.PutObjectAsync(NewObject("gone", versionId: "v1", lastModifiedMs: 1000));
        await _store.PutObjectAsync(
            NewObject("gone", versionId: "v2", lastModifiedMs: 2000, isDeleteMarker: true));
        await _store.PutObjectAsync(NewObject("kept"));

        var page = await _store.ListObjectsAsync(BucketName);

        Assert.Equal(new[] { "kept" }, page.Objects.Select(record => record.Key));

        var marker = await _store.FindObjectAsync(BucketName, "gone");
        Assert.NotNull(marker);
        Assert.True(marker.IsDeleteMarker);
    }

    [Fact]
    public async Task ListObjects_HonoursStartAfter()
    {
        await CreateBucketAsync();
        await PutAllAsync("a", "b", "c");

        var page = await _store.ListObjectsAsync(BucketName, new ListObjectsOptions { StartAfter = "a" });

        Assert.Equal(new[] { "b", "c" }, page.Objects.Select(record => record.Key));
    }

    [Fact]
    public async Task ListObjects_PagesOneThousandKeysWithoutDuplicatesOrGaps()
    {
        await CreateBucketAsync();
        var keys = Enumerable.Range(0, 1000)
            .Select(index => "item-" + index.ToString("D4", CultureInfo.InvariantCulture))
            .ToArray();
        await PutAllAsync(keys);

        var whole = await _store.ListObjectsAsync(BucketName, new ListObjectsOptions { MaxKeys = 5000 });
        Assert.Equal(1000, whole.Objects.Count);
        Assert.False(whole.IsTruncated);
        Assert.Null(whole.NextContinuationToken);

        var seen = new List<string>();
        string? token = null;
        for (var pageNumber = 0; pageNumber < 10; pageNumber++)
        {
            var page = await _store.ListObjectsAsync(
                BucketName,
                new ListObjectsOptions { MaxKeys = 333, ContinuationToken = token });

            seen.AddRange(page.Objects.Select(record => record.Key));
            token = page.NextContinuationToken;
            if (token is null)
            {
                break;
            }
        }

        Assert.Null(token);
        Assert.Equal(keys, seen);
        Assert.Equal(seen.Count, seen.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task ListObjects_PaginatesCommonPrefixesWithoutRepeatingThem()
    {
        await CreateBucketAsync();
        await PutAllAsync("a/1", "a/2", "b/1", "b/2", "root");

        var prefixes = new List<string>();
        var objects = new List<string>();
        string? token = null;
        for (var pageNumber = 0; pageNumber < 10; pageNumber++)
        {
            var page = await _store.ListObjectsAsync(
                BucketName,
                new ListObjectsOptions { Delimiter = "/", MaxKeys = 1, ContinuationToken = token });

            prefixes.AddRange(page.CommonPrefixes);
            objects.AddRange(page.Objects.Select(record => record.Key));
            token = page.NextContinuationToken;
            if (token is null)
            {
                break;
            }
        }

        Assert.Null(token);
        Assert.Equal(new[] { "a/", "b/" }, prefixes);
        Assert.Equal(new[] { "root" }, objects);
    }

    [Fact]
    public async Task ListObjects_ReturnsAnEmptyPageForAnEmptyBucket()
    {
        await CreateBucketAsync();

        var page = await _store.ListObjectsAsync(BucketName);

        Assert.Empty(page.Objects);
        Assert.Empty(page.CommonPrefixes);
        Assert.False(page.IsTruncated);
    }

    [Fact]
    public async Task ListObjects_RejectsAnUnknownBucket()
    {
        await Assert.ThrowsAsync<MetadataNotFoundException>(() => _store.ListObjectsAsync("missing"));
    }

    [Theory]
    [InlineData("not base64!")]
    [InlineData("WA==")]
    public async Task ListObjects_RejectsAMalformedContinuationToken(string token)
    {
        await CreateBucketAsync();

        await Assert.ThrowsAsync<MetadataTokenException>(
            () => _store.ListObjectsAsync(
                BucketName,
                new ListObjectsOptions { ContinuationToken = token }));
    }

    private Task CreateBucketAsync(string name = BucketName) =>
        _store.CreateBucketAsync(new BucketRecord(name, "owner", 1000L, BucketVersioning.Off, false));

    private async Task PutAllAsync(params string[] keys)
    {
        var writes = keys
            .Select((key, index) => _store.PutObjectAsync(
                NewObject(key, lastModifiedMs: index)))
            .ToArray();
        await Task.WhenAll(writes);
    }

    private static ObjectRecord NewObject(
        string key,
        string versionId = "v1",
        long lastModifiedMs = 0,
        bool isDeleteMarker = false) =>
        new(
            BucketName,
            key,
            versionId,
            true,
            isDeleteMarker,
            isDeleteMarker ? 0 : 10,
            "\"etag\"",
            lastModifiedMs,
            "text/plain",
            "STANDARD",
            "{}",
            "owner",
            isDeleteMarker ? null : "blobs/object");

    private long ScalarLong(string sql)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
