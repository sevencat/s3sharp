using System.Globalization;
using System.Security.Cryptography;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Metadata;

public sealed class MetadataTablesTests : IDisposable
{
    private const string BucketName = "media";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-metadatatables-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;

    public MetadataTablesTests()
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
    public async Task MultipartFlow_CreatesListsCompletesAndRemovesTheUpload()
    {
        await CreateBucketAsync();

        var upload = new MultipartUploadRecord(
            "upload-1",
            BucketName,
            "video/final.mp4",
            1000L,
            "owner",
            "video/mp4",
            "STANDARD",
            """{"alpha":"beta"}""",
            null);
        await _store.CreateMultipartUploadAsync(upload);

        var etags = new[] { PartETag(1), PartETag(2), PartETag(3) };
        var sizes = new long[] { 100, 200, 300 };
        for (var index = 0; index < 3; index++)
        {
            await _store.PutMultipartPartAsync(
                new MultipartPartRecord(
                    "upload-1",
                    index + 1,
                    etags[index],
                    sizes[index],
                    1100L + index,
                    null));
        }

        var parts = await _store.ListMultipartPartsAsync("upload-1");
        Assert.Equal(new[] { 1, 2, 3 }, parts.Select(part => part.PartNumber));
        Assert.Equal(etags, parts.Select(part => part.ETag));

        var completed = await _store.CompleteMultipartUploadAsync(
            "upload-1",
            new[] { 1, 2, 3 },
            "version-complete",
            "blobs/multipart",
            5000L);

        Assert.Equal(BucketName, completed.Bucket);
        Assert.Equal("video/final.mp4", completed.Key);
        Assert.Equal("version-complete", completed.VersionId);
        Assert.True(completed.IsLatest);
        Assert.Equal(600L, completed.Size);
        Assert.Equal(ExpectedMultipartETag(etags), completed.ETag);
        Assert.Equal("video/mp4", completed.ContentType);
        Assert.Equal("STANDARD", completed.StorageClass);
        Assert.Equal("""{"alpha":"beta"}""", completed.MetadataJson);
        Assert.Equal("owner", completed.OwnerId);
        Assert.Equal("blobs/multipart", completed.BlobPath);
        Assert.Equal(5000L, completed.LastModifiedMs);

        Assert.Null(await _store.FindMultipartUploadAsync("upload-1"));
        Assert.Equal(0L, ScalarLong("SELECT count(*) FROM multipart_part"));
        Assert.Equal(completed, await _store.FindObjectAsync(BucketName, "video/final.mp4"));
        Assert.Empty((await _store.ListMultipartUploadsAsync(BucketName)));
    }

    [Fact]
    public async Task AbortMultipartUpload_CascadesToParts()
    {
        await CreateBucketAsync();
        await _store.CreateMultipartUploadAsync(NewUpload("upload-2", "aborted.bin"));
        await _store.PutMultipartPartAsync(new MultipartPartRecord("upload-2", 1, PartETag(1), 10, 1, null));
        await _store.PutMultipartPartAsync(new MultipartPartRecord("upload-2", 2, PartETag(2), 10, 2, null));

        await _store.AbortMultipartUploadAsync("upload-2");

        Assert.Null(await _store.FindMultipartUploadAsync("upload-2"));
        Assert.Equal(0L, ScalarLong("SELECT count(*) FROM multipart_part"));
        await Assert.ThrowsAsync<MetadataNotFoundException>(() => _store.ListMultipartPartsAsync("upload-2"));
    }

    [Fact]
    public async Task PutMultipartPart_ReplacesAnEarlierUpload()
    {
        await CreateBucketAsync();
        await _store.CreateMultipartUploadAsync(NewUpload("upload-3", "part.bin"));

        await _store.PutMultipartPartAsync(
            new MultipartPartRecord("upload-3", 1, PartETag(1), 10, 1, null));
        await _store.PutMultipartPartAsync(
            new MultipartPartRecord("upload-3", 1, PartETag(9), 99, 2, "crc"));

        var part = Assert.Single(await _store.ListMultipartPartsAsync("upload-3"));
        Assert.Equal(PartETag(9), part.ETag);
        Assert.Equal(99L, part.Size);
        Assert.Equal("crc", part.Checksum);
    }

    [Fact]
    public async Task CompleteMultipartUpload_RejectsAMissingPart()
    {
        await CreateBucketAsync();
        await _store.CreateMultipartUploadAsync(NewUpload("upload-4", "gap.bin"));
        await _store.PutMultipartPartAsync(
            new MultipartPartRecord("upload-4", 1, PartETag(1), 10, 1, null));

        await Assert.ThrowsAsync<MetadataConflictException>(
            () => _store.CompleteMultipartUploadAsync(
                "upload-4",
                new[] { 1, 2 },
                "v1",
                null,
                100L));

        Assert.NotNull(await _store.FindMultipartUploadAsync("upload-4"));
    }

    [Fact]
    public async Task CompleteMultipartUpload_RejectsUnorderedPartNumbers()
    {
        await CreateBucketAsync();
        await _store.CreateMultipartUploadAsync(NewUpload("upload-5", "order.bin"));

        await Assert.ThrowsAsync<ArgumentException>(
            () => _store.CompleteMultipartUploadAsync(
                "upload-5",
                new[] { 2, 1 },
                "v1",
                null,
                100L));
    }

    [Fact]
    public async Task CompleteMultipartUpload_RejectsAnUnknownUpload()
    {
        await Assert.ThrowsAsync<MetadataNotFoundException>(
            () => _store.CompleteMultipartUploadAsync("missing", new[] { 1 }, "v1", null, 100L));
    }

    [Fact]
    public async Task ListMultipartUploads_FiltersByPrefixInKeyOrder()
    {
        await CreateBucketAsync();
        await _store.CreateMultipartUploadAsync(NewUpload("u3", "logs/b.log"));
        await _store.CreateMultipartUploadAsync(NewUpload("u1", "data/c.bin"));
        await _store.CreateMultipartUploadAsync(NewUpload("u2", "logs/a.log"));

        var all = await _store.ListMultipartUploadsAsync(BucketName);
        Assert.Equal(new[] { "data/c.bin", "logs/a.log", "logs/b.log" }, all.Select(upload => upload.Key));

        var logs = await _store.ListMultipartUploadsAsync(BucketName, "logs/");
        Assert.Equal(new[] { "logs/a.log", "logs/b.log" }, logs.Select(upload => upload.Key));
        Assert.Equal(new[] { "u2", "u3" }, logs.Select(upload => upload.UploadId));
    }

    [Fact]
    public async Task AccessKeys_RoundTripUpsertAndDelete()
    {
        var root = new AccessKeyRecord("AKIA1", "secret-one", AccessKeyStatus.Enabled, true, "root", 100L, null);
        await _store.PutAccessKeyAsync(root);
        Assert.Equal(root, await _store.FindAccessKeyAsync("AKIA1"));

        await _store.PutAccessKeyAsync(
            new AccessKeyRecord("AKIA1", "secret-two", AccessKeyStatus.Disabled, false, null, 999L, 5000L));

        var updated = await _store.FindAccessKeyAsync("AKIA1");
        Assert.NotNull(updated);
        Assert.Equal("secret-two", updated.SecretAccessKey);
        Assert.Equal(AccessKeyStatus.Disabled, updated.Status);
        Assert.False(updated.IsRoot);
        Assert.Null(updated.Description);
        Assert.Equal(100L, updated.CreatedAtMs);
        Assert.Equal(5000L, updated.ExpiresAtMs);

        await _store.PutAccessKeyAsync(
            new AccessKeyRecord("AKIA0", "secret-zero", AccessKeyStatus.Enabled, false, null, 100L, null));
        Assert.Equal(new[] { "AKIA0", "AKIA1" }, (await _store.ListAccessKeysAsync()).Select(key => key.AccessKeyId));

        Assert.True(await _store.DeleteAccessKeyAsync("AKIA1"));
        Assert.False(await _store.DeleteAccessKeyAsync("AKIA1"));
        Assert.Null(await _store.FindAccessKeyAsync("AKIA1"));
    }

    [Fact]
    public async Task StsSessions_AreUniqueAndExpiredOnesCanBePurged()
    {
        var first = new StsSessionRecord("token-a", "ak", "secret", "parent", 10L, 100L, """{"p":1}""");
        var second = new StsSessionRecord("token-b", "ak", "secret", "parent", 10L, 300L, null);
        await _store.CreateStsSessionAsync(first);
        await _store.CreateStsSessionAsync(second);

        Assert.Equal(first, await _store.FindStsSessionAsync("token-a"));

        await Assert.ThrowsAsync<MetadataConflictException>(() => _store.CreateStsSessionAsync(first));

        Assert.Equal(1, await _store.DeleteExpiredStsSessionsAsync(200L));
        Assert.Null(await _store.FindStsSessionAsync("token-a"));
        Assert.NotNull(await _store.FindStsSessionAsync("token-b"));
        Assert.Equal(0, await _store.DeleteExpiredStsSessionsAsync(200L));
    }

    [Fact]
    public async Task StsSession_CanBeRevokedByToken()
    {
        await _store.CreateStsSessionAsync(
            new StsSessionRecord("token-r", "ak", "secret", "parent", 10L, 100L, null));

        Assert.True(await _store.DeleteStsSessionAsync("token-r"));
        Assert.False(await _store.DeleteStsSessionAsync("token-r"));
        Assert.Null(await _store.FindStsSessionAsync("token-r"));
    }

    [Fact]
    public async Task BucketPolicy_IsUniquePerBucketAndDeletable()
    {
        await CreateBucketAsync();

        await _store.PutBucketPolicyAsync(new BucketPolicyRecord(BucketName, """{"v":1}""", 100L));
        await _store.PutBucketPolicyAsync(new BucketPolicyRecord(BucketName, """{"v":2}""", 200L));

        var policy = await _store.FindBucketPolicyAsync(BucketName);
        Assert.NotNull(policy);
        Assert.Equal("""{"v":2}""", policy.Document);
        Assert.Equal(200L, policy.UpdatedAtMs);
        Assert.Equal(1L, ScalarLong("SELECT count(*) FROM bucket_policy"));

        Assert.True(await _store.DeleteBucketPolicyAsync(BucketName));
        Assert.False(await _store.DeleteBucketPolicyAsync(BucketName));
        Assert.Null(await _store.FindBucketPolicyAsync(BucketName));
    }

    [Fact]
    public async Task PutBucketPolicy_RejectsAnUnknownBucket()
    {
        await Assert.ThrowsAsync<MetadataNotFoundException>(
            () => _store.PutBucketPolicyAsync(new BucketPolicyRecord("missing", "{}", 1L)));
    }

    [Fact]
    public async Task LifecycleRules_AreKeyedByBucketAndRuleId()
    {
        await CreateBucketAsync();
        await CreateBucketAsync("archive");

        await _store.PutLifecycleRuleAsync(
            new LifecycleRuleRecord(BucketName, "rule-b", true, "logs/", 30, """{"b":1}""", 100L));
        await _store.PutLifecycleRuleAsync(
            new LifecycleRuleRecord(BucketName, "rule-a", false, string.Empty, null, """{"a":1}""", 100L));
        await _store.PutLifecycleRuleAsync(
            new LifecycleRuleRecord("archive", "rule-a", true, string.Empty, 1, """{"other":1}""", 100L));

        await _store.PutLifecycleRuleAsync(
            new LifecycleRuleRecord(BucketName, "rule-a", true, "tmp/", 7, """{"a":2}""", 200L));

        var rules = await _store.ListLifecycleRulesAsync(BucketName);
        Assert.Equal(new[] { "rule-a", "rule-b" }, rules.Select(rule => rule.RuleId));
        Assert.True(rules[0].Enabled);
        Assert.Equal("tmp/", rules[0].FilterPrefix);
        Assert.Equal(7, rules[0].ExpirationDays);
        Assert.Equal("""{"a":2}""", rules[0].Document);

        Assert.True(await _store.DeleteLifecycleRuleAsync(BucketName, "rule-b"));
        Assert.False(await _store.DeleteLifecycleRuleAsync(BucketName, "rule-b"));
        Assert.Single(await _store.ListLifecycleRulesAsync(BucketName));
        Assert.Single(await _store.ListLifecycleRulesAsync("archive"));
    }

    [Fact]
    public async Task Settings_UpsertListAndDelete()
    {
        await _store.SetSettingAsync("beta", "2", 100L);
        await _store.SetSettingAsync("alpha", "1", 100L);
        await _store.SetSettingAsync("alpha", "3", 200L);

        Assert.Equal("3", await _store.GetSettingAsync("alpha"));
        Assert.Null(await _store.GetSettingAsync("missing"));

        var settings = await _store.ListSettingsAsync();
        Assert.Equal(new[] { "alpha", "beta" }, settings.Select(setting => setting.Name));
        Assert.Equal(200L, settings[0].UpdatedAtMs);

        Assert.True(await _store.DeleteSettingAsync("alpha"));
        Assert.False(await _store.DeleteSettingAsync("alpha"));
        Assert.Null(await _store.GetSettingAsync("alpha"));
    }

    [Fact]
    public async Task AuditEvents_AssignIdsAndFilterByTimeRange()
    {
        var first = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 100L, "alice", "GetObject", BucketName, "a/猫", 200, "10.0.0.1", """{"x":1}"""));
        var second = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 200L, "bob", "PutObject", BucketName, "b.txt", 201, null, null));
        await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 300L, null, "DeleteObject", null, null, null, null, null));

        Assert.Equal(first + 1, second);

        var middle = await _store.ListAuditEventsAsync(100L, 300L);
        Assert.Equal(new[] { first, second }, middle.Select(record => record.Id!.Value));
        Assert.Equal("a/猫", middle[0].Key);
        Assert.Equal(200, middle[0].StatusCode);
        Assert.Equal("10.0.0.1", middle[0].RemoteAddress);

        var latest = await _store.ListAuditEventsAsync(300L, 400L);
        var record = Assert.Single(latest);
        Assert.Null(record.Actor);
        Assert.Null(record.Bucket);
        Assert.Null(record.Key);
        Assert.Null(record.StatusCode);

        Assert.Empty(await _store.ListAuditEventsAsync(400L, 500L));
        Assert.Single(await _store.ListAuditEventsAsync(0L, long.MaxValue, limit: 1));
    }

    [Fact]
    public async Task AuditEvents_DescendingCursorBreaksTimestampTiesById()
    {
        // Two rows share a timestamp; the id must decide both the order and the cursor.
        var older = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 500L, "alice", "OlderTie", null, null, 200, null, null));
        var newer = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 500L, "alice", "NewerTie", null, null, 200, null, null));
        var last = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 400L, "alice", "Fourth", null, null, 200, null, null));

        var all = await _store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue);
        Assert.Equal(new[] { newer, older, last }, all.Select(record => record.Id!.Value));

        var firstPage = await _store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue, limit: 2);
        Assert.Equal(new[] { newer, older }, firstPage.Select(record => record.Id!.Value));

        // Feeding the last row of the page back in skips its timestamp tie, not just its timestamp.
        var secondPage = await _store.ListAuditEventsDescendingAsync(500L, older);
        Assert.Equal(last, Assert.Single(secondPage).Id);

        // An id below every real id at that timestamp skips the whole timestamp.
        var afterTie = await _store.ListAuditEventsDescendingAsync(500L, 0L);
        Assert.Equal(last, Assert.Single(afterTie).Id);
    }

    [Fact]
    public async Task AuditRetention_DeletesEventsOlderThanTheCutoff()
    {
        var oldOne = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 100L, "alice", "OldOne", null, null, 200, null, null));
        var oldTwo = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 200L, "alice", "OldTwo", null, null, 200, null, null));
        var recent = await _store.AppendAuditEventAsync(
            new AuditEventRecord(null, 400L, "alice", "Recent", null, null, 200, null, null));

        Assert.Equal(2, await _store.TrimAuditEventsAsync(300L, keepAtLeast: 0));

        var remaining = await _store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue);
        Assert.Equal(recent, Assert.Single(remaining).Id);
        Assert.DoesNotContain(remaining, row => row.Id == oldOne || row.Id == oldTwo);
    }

    [Fact]
    public async Task AuditRetention_KeepsTheNewestRowsEvenWhenTheyAreExpired()
    {
        for (var i = 0; i < 4; i++)
        {
            await _store.AppendAuditEventAsync(
                new AuditEventRecord(null, 100L + i, "alice", $"Old{i}", null, null, 200, null, null));
        }

        // Every row is older than the cutoff, but the newest two must survive
        // so a quiet host never ends up with an empty timeline.
        Assert.Equal(2, await _store.TrimAuditEventsAsync(1_000L, keepAtLeast: 2));

        var remaining = await _store.ListAuditEventsDescendingAsync(long.MaxValue, long.MaxValue);
        Assert.Equal(new[] { "Old3", "Old2" }, remaining.Select(row => row.Action));
    }

    private Task CreateBucketAsync(string name = BucketName) =>
        _store.CreateBucketAsync(new BucketRecord(name, "owner", 1000L, BucketVersioning.Off, false));

    private static MultipartUploadRecord NewUpload(string uploadId, string key) =>
        new(uploadId, BucketName, key, 1000L, "owner", null, "STANDARD", "{}", null);

    private static string PartETag(byte seed) =>
        "\"" + Convert.ToHexString(MD5.HashData(new[] { seed })).ToLowerInvariant() + "\"";

    private static string ExpectedMultipartETag(IReadOnlyList<string> etags)
    {
        var digests = new List<byte>(etags.Count * 16);
        foreach (var etag in etags)
        {
            digests.AddRange(Convert.FromHexString(etag.Trim('"')));
        }

        var hash = MD5.HashData(digests.ToArray());
        return "\"" + Convert.ToHexString(hash).ToLowerInvariant() + "-" +
            etags.Count.ToString(CultureInfo.InvariantCulture) + "\"";
    }

    private long ScalarLong(string sql)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
