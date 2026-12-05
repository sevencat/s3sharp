using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using S3Sharp.Storage.Data;
using Xunit;
using Xunit.Abstractions;

namespace S3Sharp.Tests.Acceptance;

/// <summary>
/// M7d: the standalone host, killed the way a machine dies and then restarted on the same data
/// directory. Unlike the metadata durability test, nothing here runs in-process: the real
/// <c>S3Sharp.Host</c> executable is started as a child process, written to over the S3 API, and
/// terminated with <see cref="Process.Kill(bool)"/> (the Windows equivalent of SIGKILL) before it
/// can flush, checkpoint WAL or run a dispose path.
/// </summary>
/// <remarks>
/// The test seeds three kinds of durable state — committed objects, a multipart upload that is
/// complete-able, and one that will be aborted — then checks what a restart may and may not show:
/// every acknowledged object still reads back verbatim, an object that was never committed stays
/// invisible, the open multipart can still be completed or aborted, and leftover crash residue (a
/// temporary manifest file, an object directory with no metadata row) does not block later writes.
/// </remarks>
public sealed class M7CrashRecoveryAcceptanceTests : IAsyncLifetime
{
    private const string Region = "us-east-1";
    private const string RootAccessKeyId = "AKIAIOSFODNN7EXAMPLE";
    private const string RootSecretKey = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Bucket = "m7-recovery";
    private const string CompleteKey = "pending/complete.bin";
    private const string AbortKey = "pending/abort.bin";
    private const int PartSize = 5 * 1024 * 1024;

    private static readonly int[] ObjectSizes =
    {
        1,
        1024,
        8 * 1024,
        64 * 1024,
        256 * 1024,
        1024 * 1024,
        2 * 1024 * 1024,
        3 * 1024 * 1024,
    };

    private readonly string _dataDirectory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m7-recovery-" + Guid.NewGuid().ToString("N"));

    private readonly StringBuilder _hostLog = new();
    private readonly List<Process> _hosts = new();
    private readonly ITestOutputHelper _output;

    public M7CrashRecoveryAcceptanceTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dataDirectory);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var process in _hosts)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }

            process.Dispose();
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(_dataDirectory))
                {
                    Directory.Delete(_dataDirectory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                await Task.Delay(50);
            }
            catch (UnauthorizedAccessException)
            {
                await Task.Delay(50);
            }
        }
    }

    [Fact]
    public async Task KillDashNine_ThenRestart_KeepsAcknowledgedObjectsAndLeavesNoDirtyEntries()
    {
        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var index = 0; index < ObjectSizes.Length; index++)
        {
            payloads["crash/" + index.ToString("D3", CultureInfo.InvariantCulture)] =
                CreatePayload(ObjectSizes[index], index + 1);
        }

        var completeFirst = CreatePayload(PartSize, 101);
        var completeTail = CreatePayload(512 * 1024, 102);
        var abortPayload = CreatePayload(512 * 1024, 103);

        // ---- first run: seed objects and leave two multipart uploads open -------------------
        var firstPort = FreePort();
        var first = StartHost(firstPort, "host-1");
        var startup = Stopwatch.StartNew();
        await WaitUntilListeningAsync(first, firstPort, "host-1");

        string completeUploadId;
        PartETag completePart1;
        PartETag completePart2;
        string abortUploadId;

        using (var client = CreateClient(firstPort))
        {
            await client.PutBucketAsync(new PutBucketRequest { BucketName = Bucket });

            foreach (var (key, payload) in payloads)
            {
                await PutBytesAsync(client, key, payload);
            }

            var completeUpload = await client.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = CompleteKey,
                    ContentType = "application/octet-stream",
                });

            completeUploadId = completeUpload.UploadId;
            completePart1 = await UploadPartAsync(client, CompleteKey, completeUploadId, 1, completeFirst);
            completePart2 = await UploadPartAsync(client, CompleteKey, completeUploadId, 2, completeTail);

            var abortUpload = await client.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = AbortKey,
                    ContentType = "application/octet-stream",
                });

            abortUploadId = abortUpload.UploadId;
            await UploadPartAsync(client, AbortKey, abortUploadId, 1, abortPayload);
        }

        _output.WriteLine(
            $"seeded {payloads.Count} objects, 2 multipart parts and an abortable upload in "
            + $"{startup.Elapsed.TotalSeconds:F2}s");

        Assert.NotNull(FindObjectDirectory(XlObjectStore.MultipartObjectId(completeUploadId)));
        Assert.NotNull(FindObjectDirectory(XlObjectStore.MultipartObjectId(abortUploadId)));

        // ---- kill -9 ------------------------------------------------------------------------
        first.Kill(entireProcessTree: true);
        using (var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            await first.WaitForExitAsync(exitTimeout.Token);
        }

        _output.WriteLine($"host-1 terminated with exit code {first.ExitCode} (no graceful shutdown)");

        // What a crash between the payload write and the metadata commit can leave behind. None
        // of it may be visible as an object or block the next write.
        var residue = InjectCrashResidue();

        // ---- restart on the same data directory ---------------------------------------------
        var secondPort = FreePort();
        var second = StartHost(secondPort, "host-2");
        var restart = Stopwatch.StartNew();
        await WaitUntilListeningAsync(second, secondPort, "host-2");
        _output.WriteLine($"host-2 accepted connections on the same data directory in {restart.Elapsed.TotalSeconds:F2}s");

        using (var client = CreateClient(secondPort))
        {
            // No ghost rows: exactly the acknowledged keys, nothing from either open upload.
            var keys = await ListKeysAsync(client);
            Assert.Equal(
                payloads.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray(),
                keys.ToArray());

            foreach (var (key, expected) in payloads)
            {
                var actual = await GetBytesAsync(client, key);
                Assert.Equal(expected.Length, actual.Length);
                Assert.True(
                    actual.AsSpan().SequenceEqual(expected),
                    $"'{key}' did not survive the kill verbatim.");
            }

            _output.WriteLine($"verified {payloads.Count} acknowledged objects after the restart");

            // An upload whose parts were written before the kill can still be completed.
            var completed = await client.CompleteMultipartUploadAsync(
                new CompleteMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = CompleteKey,
                    UploadId = completeUploadId,
                    PartETags = new List<PartETag> { completePart1, completePart2 },
                });

            Assert.Matches("^\"[0-9a-f]{32}-2\"$", completed.ETag);

            var joined = await GetBytesAsync(client, CompleteKey);
            Assert.Equal(completeFirst.Length + completeTail.Length, joined.Length);
            Assert.True(
                joined.AsSpan(0, completeFirst.Length).SequenceEqual(completeFirst),
                "The first part of the recovered upload changed.");
            Assert.True(
                joined.AsSpan(completeFirst.Length).SequenceEqual(completeTail),
                "The last part of the recovered upload changed.");

            _output.WriteLine($"completed '{CompleteKey}' from parts uploaded before the kill");

            // The other upload is still known, so it can be listed and then aborted.
            var parts = await client.ListPartsAsync(
                new ListPartsRequest
                {
                    BucketName = Bucket,
                    Key = AbortKey,
                    UploadId = abortUploadId,
                });

            var part = Assert.Single(parts.Parts);
            Assert.Equal(1, part.PartNumber);
            Assert.Equal(Convert.ToInt64(abortPayload.Length, CultureInfo.InvariantCulture), Convert.ToInt64(part.Size, CultureInfo.InvariantCulture));

            var abortObjectId = XlObjectStore.MultipartObjectId(abortUploadId);
            Assert.NotNull(FindObjectDirectory(abortObjectId));

            await client.AbortMultipartUploadAsync(
                new AbortMultipartUploadRequest
                {
                    BucketName = Bucket,
                    Key = AbortKey,
                    UploadId = abortUploadId,
                });

            var missing = await Assert.ThrowsAsync<AmazonS3Exception>(
                () => client.ListPartsAsync(
                    new ListPartsRequest
                    {
                        BucketName = Bucket,
                        Key = AbortKey,
                        UploadId = abortUploadId,
                    }));

            Assert.Equal("NoSuchUpload", missing.ErrorCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Null(FindObjectDirectory(abortObjectId));

            var uploads = await client.ListMultipartUploadsAsync(
                new ListMultipartUploadsRequest { BucketName = Bucket });
            // The SDK leaves the collection null when the response has no <Upload> elements.
            Assert.True(
                uploads.MultipartUploads is null || uploads.MultipartUploads.Count == 0,
                "An aborted upload is still listed.");

            _output.WriteLine($"aborted '{AbortKey}' and its part directory is gone from every disk");

            // The crash residue must not block later writes, including replacing a key.
            var replacement = CreatePayload(300 * 1024, 201);
            await PutBytesAsync(client, "crash/000", replacement);

            var fresh = CreatePayload(1024 * 1024, 202);
            await PutBytesAsync(client, "post/restart.bin", fresh);

            var replaced = await GetBytesAsync(client, "crash/000");
            Assert.True(
                replaced.AsSpan().SequenceEqual(replacement),
                "Overwriting a key after a crash did not take effect.");

            var freshRead = await GetBytesAsync(client, "post/restart.bin");
            Assert.True(
                freshRead.AsSpan().SequenceEqual(fresh),
                "A new object written after the restart did not read back verbatim.");

            var finalKeys = await ListKeysAsync(client);
            var expectedKeys = payloads.Keys
                .Append(CompleteKey)
                .Append("post/restart.bin")
                .OrderBy(key => key, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(expectedKeys, finalKeys.ToArray());

            Assert.True(
                File.Exists(residue.StrayManifest),
                "The stray manifest file was removed, so the test no longer proves it is ignored.");
            Assert.True(
                Directory.Exists(residue.OrphanDirectory),
                "The orphan object directory was removed, so the test no longer proves it is ignored.");

            _output.WriteLine(
                $"post-restart writes OK with crash residue present; {finalKeys.Count} keys listed");
        }

        second.Kill(entireProcessTree: true);
        using (var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            await second.WaitForExitAsync(exitTimeout.Token);
        }
    }

    /// <summary>
    /// Leaves the two artefacts a kill can strand: the unique temporary file a manifest write uses
    /// (renamed into place only at the end), and an object directory whose metadata row was never
    /// committed. Both are invisible to listings and must stay harmless.
    /// </summary>
    private CrashResidue InjectCrashResidue()
    {
        // Deliberately not 'crash/000': that key is overwritten later, and replacing it removes
        // the old directory (and the residue with it), which would mask the check.
        var manifest = FindManifestOf("crash/007");

        var stray = Path.Combine(
            Path.GetDirectoryName(manifest)!,
            XlLayout.ManifestFileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(stray, "{\"crc\":0,\"partial\":true}");

        var orphan = Path.Combine(
            _dataDirectory,
            XlLayout.ObjectRelativePath(Bucket, new string('0', 32)));
        Directory.CreateDirectory(orphan);
        File.WriteAllBytes(Path.Combine(orphan, XlLayout.PayloadFileName), CreatePayload(4096, 999));

        _output.WriteLine($"injected crash residue: '{stray}' and orphan '{orphan}'");
        return new CrashResidue(stray, orphan);
    }

    private static async Task PutBytesAsync(AmazonS3Client client, string key, byte[] payload)
    {
        using var stream = new MemoryStream(payload, writable: false);
        var response = await client.PutObjectAsync(
            new PutObjectRequest
            {
                BucketName = Bucket,
                Key = key,
                InputStream = stream,
                ContentType = "application/octet-stream",
            });

        Assert.False(string.IsNullOrWhiteSpace(response.ETag), $"PutObject '{key}' returned no ETag.");
    }

    private static async Task<PartETag> UploadPartAsync(
        AmazonS3Client client,
        string key,
        string uploadId,
        int partNumber,
        byte[] payload)
    {
        // UploadPart slices the stream by PartSize, which the SDK only supports over a seekable
        // source; UseChunkEncoding still defaults to true.
        using var stream = new MemoryStream(payload, writable: false);
        var response = await client.UploadPartAsync(
            new UploadPartRequest
            {
                BucketName = Bucket,
                Key = key,
                UploadId = uploadId,
                PartNumber = partNumber,
                InputStream = stream,
                PartSize = payload.Length,
            });

        Assert.False(string.IsNullOrWhiteSpace(response.ETag), $"UploadPart {partNumber} returned no ETag.");
        return new PartETag(partNumber, response.ETag);
    }

    private static async Task<List<string>> ListKeysAsync(AmazonS3Client client)
    {
        var keys = new List<string>();
        string? token = null;
        do
        {
            var response = await client.ListObjectsV2Async(
                new ListObjectsV2Request
                {
                    BucketName = Bucket,
                    ContinuationToken = token,
                });

            keys.AddRange(response.S3Objects.Select(s3Object => s3Object.Key));
            token = response.IsTruncated == true ? response.NextContinuationToken : null;
        }
        while (token is not null);

        return keys;
    }

    private static async Task<byte[]> GetBytesAsync(AmazonS3Client client, string key)
    {
        using var response = await client.GetObjectAsync(
            new GetObjectRequest
            {
                BucketName = Bucket,
                Key = key,
                ChecksumMode = ChecksumMode.ENABLED,
            });

        using var buffer = new MemoryStream();
        await response.ResponseStream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private static AmazonS3Client CreateClient(int port) =>
        new(
            new BasicAWSCredentials(RootAccessKeyId, RootSecretKey),
            new AmazonS3Config
            {
                ServiceURL = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture),
                ForcePathStyle = true,
                AuthenticationRegion = Region,
                MaxErrorRetry = 0,
                Timeout = TimeSpan.FromMinutes(5),
            });

    private Process StartHost(int port, string tag)
    {
        var (fileName, arguments, workingDirectory) = HostCommand();
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));

        // A developer's .env next to the host executable must not redirect the port or the data
        // directory. Pointing the loader at a missing file makes the search stop there.
        startInfo.Environment["S3SHARP_ENV_FILE"] = Path.Combine(_dataDirectory, "no.env");
        startInfo.Environment["S3SHARP_DATA_DIR"] = _dataDirectory;
        startInfo.Environment["S3SHARP_ACCESS_KEY_ID"] = RootAccessKeyId;
        startInfo.Environment["S3SHARP_SECRET_ACCESS_KEY"] = RootSecretKey;
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        // The test needs the process alive, not its request log.
        startInfo.Environment["Logging__LogLevel__Default"] = "Warning";

        var process = new Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, eventArgs) => Append(tag, "out", eventArgs.Data);
        process.ErrorDataReceived += (_, eventArgs) => Append(tag, "err", eventArgs.Data);

        Assert.True(process.Start(), $"Could not start {fileName}.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _hosts.Add(process);
        return process;
    }

    private void Append(string tag, string stream, string? line)
    {
        if (line is null)
        {
            return;
        }

        lock (_hostLog)
        {
            _hostLog.Append(tag).Append(' ').Append(stream).Append(": ").AppendLine(line);
        }
    }

    /// <summary>
    /// Polls the S3 port until any HTTP response arrives. The host logs its address at
    /// information level, which this test suppresses to keep the pipe quiet, so readiness has to
    /// come from the socket itself.
    /// </summary>
    private async Task WaitUntilListeningAsync(Process process, int port, string tag)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(120);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"{tag} exited with code {process.ExitCode} before it listened.{Environment.NewLine}{HostLog()}");
            }

            try
            {
                using var response = await http.GetAsync(
                    "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/",
                    HttpCompletionOption.ResponseHeadersRead);
                return;
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            catch (TaskCanceledException)
            {
                // Accepting the connection but not answering yet.
            }

            await Task.Delay(100);
        }

        throw new TimeoutException(
            $"{tag} did not answer on port {port} within 120 s.{Environment.NewLine}{HostLog()}");
    }

    private string HostLog()
    {
        lock (_hostLog)
        {
            return _hostLog.ToString();
        }
    }

    private string? FindObjectDirectory(string objectId)
    {
        var directory = Path.Combine(_dataDirectory, XlLayout.ObjectRelativePath(Bucket, objectId));
        return Directory.Exists(directory) ? directory : null;
    }

    /// <summary>
    /// Finds the <c>xl.meta</c> of one key by its document content. The object id is derived from
    /// a GUID at upload time, so the test has no cheaper way to name the directory a crash will
    /// have stranded a temporary file in.
    /// </summary>
    private string FindManifestOf(string key)
    {
        foreach (var manifest in Directory.GetFiles(
                     _dataDirectory, XlLayout.ManifestFileName, SearchOption.AllDirectories))
        {
            if (File.ReadAllText(manifest).Contains(key, StringComparison.Ordinal))
            {
                return manifest;
            }
        }

        throw new InvalidOperationException($"No manifest under '{_dataDirectory}' describes '{key}'.");
    }

    private static byte[] CreatePayload(int length, int seed)
    {
        var payload = new byte[length];
        var state = (uint)(seed * 2654435761u + 1);
        for (var index = 0; index < payload.Length; index++)
        {
            state = unchecked(state * 1664525u + 1013904223u);
            payload[index] = (byte)(state >> 24);
        }

        return payload;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static (string FileName, string[] Arguments, string WorkingDirectory) HostCommand()
    {
        var framework = "net" + Environment.Version.Major.ToString(CultureInfo.InvariantCulture) + ".0";
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var directory = Path.Combine(
            RepositoryRoot(), "src", "S3Sharp.Host", "bin", configuration, framework);

        var appHost = Path.Combine(directory, "S3Sharp.Host.exe");
        if (File.Exists(appHost))
        {
            return (appHost, Array.Empty<string>(), directory);
        }

        return ("dotnet", new[] { "exec", Path.Combine(directory, "S3Sharp.Host.dll") }, directory);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "S3Sharp.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("Could not find the repository root from the test output directory.");
    }

    private sealed record CrashResidue(string StrayManifest, string OrphanDirectory);
}
