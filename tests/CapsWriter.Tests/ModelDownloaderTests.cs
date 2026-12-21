using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using CapsWriter.Asr;
using CapsWriter.Platform.Models;

namespace CapsWriter.Tests;

public sealed class ModelDownloaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cw-model-tests-" + Guid.NewGuid().ToString("N"));
    private string Target => Path.Combine(_root, "models");
    private string Cache => Path.Combine(_root, "cache");
    private static readonly byte[][] ModelBytes = [[1, 2, 3], [4, 5, 6, 7], [8, 9, 10, 11, 12]];

    public ModelDownloaderTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task DownloadsVerifiesNestedArchiveAndPreservesUnrelatedFiles()
    {
        var zip = Archive();
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "keep.txt"), "keep");
        var stages = new List<ModelDownloadStage>();
        using var server = new Handler((_, _) => Response(zip));
        using var client = new HttpClient(server);
        await new ModelDownloader(client, Package(zip)).DownloadAndInstallAsync(Target, Cache,
            new Reports(p => stages.Add(p.Stage)));

        Assert.True(QwenAsrModel.IsReady(Target));
        for (int i = 0; i < QwenAsrModel.Files.Count; i++)
            Assert.Equal(ModelBytes[i], File.ReadAllBytes(Path.Combine(Target, QwenAsrModel.Files[i])));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Target, "keep.txt")));
        Assert.Equal(Enum.GetValues<ModelDownloadStage>(), stages.Distinct());
        Assert.False(QwenAsrModel.HasIncompleteInstallation(Target));
        Assert.False(Directory.Exists(Path.Combine(Target, ".capswriter-model-transaction")));
        Assert.Empty(Directory.GetDirectories(Cache));
    }

    [Fact]
    public async Task ExistingCompatibleFilesAreReusedWithoutNetworkOrPackageHashing()
    {
        Directory.CreateDirectory(Target);
        foreach (var name in QwenAsrModel.Files) File.WriteAllBytes(Path.Combine(Target, name), [42]);
        using var server = new Handler((_, _) => throw new InvalidOperationException("Must not download"));
        using var client = new HttpClient(server);
        await new ModelDownloader(client).DownloadAndInstallAsync(Target, Cache);
        Assert.Equal(0, server.Calls);
        Assert.False(Directory.Exists(Cache));
    }

    [Fact]
    public async Task BadHashDeletesTheDownloadAndLeavesOriginalFilesAlone()
    {
        var zip = Archive();
        Directory.CreateDirectory(Target);
        var original = Path.Combine(Target, QwenAsrModel.FrontendFile);
        File.WriteAllBytes(original, [99]);
        using var server = new Handler((_, _) => Response(zip));
        using var client = new HttpClient(server);
        var downloader = new ModelDownloader(client, new ModelPackage(new Uri("https://example.test/model.zip"), new string('0', 64)));
        await Assert.ThrowsAsync<InvalidDataException>(() => downloader.DownloadAndInstallAsync(Target, Cache));
        Assert.Equal(new byte[] { 99 }, File.ReadAllBytes(original));
        Assert.Empty(Directory.GetFiles(Cache, "*.part"));
        Assert.False(QwenAsrModel.HasIncompleteInstallation(Target));
    }

    [Fact]
    public async Task ForcedRepairDoesNotTouchACompleteModelUntilANewPackageIsVerified()
    {
        var zip = Archive();
        Directory.CreateDirectory(Target);
        foreach (var name in QwenAsrModel.Files) File.WriteAllBytes(Path.Combine(Target, name), [42]);
        using var server = new Handler((_, _) => Response(zip));
        using var client = new HttpClient(server);
        var badPackage = new ModelPackage(new Uri("https://example.test/model.zip"), new string('0', 64));
        await Assert.ThrowsAsync<InvalidDataException>(() => new ModelDownloader(client, badPackage)
            .DownloadAndInstallAsync(Target, Cache, forceDownload: true));
        Assert.True(QwenAsrModel.IsReady(Target));
        foreach (var name in QwenAsrModel.Files)
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(Target, name)));

        await new ModelDownloader(client, Package(zip)).DownloadAndInstallAsync(Target, Cache, forceDownload: true);
        Assert.Equal(2, server.Calls);
        Assert.Equal(ModelBytes[0], File.ReadAllBytes(Path.Combine(Target, QwenAsrModel.FrontendFile)));
    }

    [Fact]
    public async Task ResumesAnIncompleteResponseWithTheExactRange()
    {
        var zip = Archive();
        int half = zip.Length / 2;
        using var server = new Handler((request, call) =>
        {
            if (call == 1)
            {
                Assert.Null(request.Headers.Range);
                var response = Response(zip[..half]);
                response.Content.Headers.ContentLength = zip.Length;
                return response;
            }
            Assert.Equal(half, request.Headers.Range!.Ranges.Single().From);
            return Partial(zip, half);
        });
        using var client = new HttpClient(server);
        await new ModelDownloader(client, Package(zip)).DownloadAndInstallAsync(Target, Cache);
        Assert.Equal(2, server.Calls);
        Assert.True(QwenAsrModel.IsReady(Target));
    }

    [Fact]
    public async Task IgnoredRangeRestartsInsteadOfAppending()
    {
        var zip = Archive();
        SeedPart(zip, zip[..20]);
        using var server = new Handler((request, _) =>
        {
            Assert.Equal(20, request.Headers.Range!.Ranges.Single().From);
            return Response(zip);
        });
        using var client = new HttpClient(server);
        await new ModelDownloader(client, Package(zip)).DownloadAndInstallAsync(Target, Cache);
        Assert.True(QwenAsrModel.IsReady(Target));
    }

    [Fact]
    public async Task InvalidRangeIsDiscardedBeforeRetry()
    {
        var zip = Archive();
        SeedPart(zip, zip[..20]);
        using var server = new Handler((request, call) =>
        {
            if (call == 1) return Partial(zip, 10);
            Assert.Null(request.Headers.Range);
            return Response(zip);
        });
        using var client = new HttpClient(server);
        await new ModelDownloader(client, Package(zip)).DownloadAndInstallAsync(Target, Cache);
        Assert.Equal(2, server.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RangeNotSatisfiableUsesCompleteCacheOrRestartsCorruptCache(bool complete)
    {
        var zip = Archive();
        SeedPart(zip, complete ? zip : [1, 2, 3]);
        using var server = new Handler((_, call) => call == 1
            ? new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) : Response(zip));
        using var client = new HttpClient(server);
        await new ModelDownloader(client, Package(zip)).DownloadAndInstallAsync(Target, Cache);
        Assert.Equal(complete ? 1 : 2, server.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3)]
    [InlineData(HttpStatusCode.NotFound, 1)]
    public async Task NetworkRetriesAreBoundedAndPermanentErrorsDoNotRetry(HttpStatusCode code, int calls)
    {
        using var server = new Handler((_, _) => new HttpResponseMessage(code));
        using var client = new HttpClient(server);
        await Assert.ThrowsAsync<HttpRequestException>(() => new ModelDownloader(client).DownloadAndInstallAsync(Target, Cache));
        Assert.Equal(calls, server.Calls);
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public async Task CancelledDownloadKeepsPartialDataForTheNextCall()
    {
        var bytes = QwenAsrModel.Files.Select((_, i) => Enumerable.Repeat((byte)(i + 1), 100000).ToArray()).ToArray();
        var zip = Archive(bytes: bytes);
        using var stop = new CancellationTokenSource();
        using var server = new Handler((request, _) => request.Headers.Range is { } range
            ? Partial(zip, (int)range.Ranges.Single().From!.Value) : Response(zip));
        using var client = new HttpClient(server);
        var downloader = new ModelDownloader(client, Package(zip));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => downloader.DownloadAndInstallAsync(Target, Cache,
            new Reports(p => { if (p.Stage == ModelDownloadStage.Downloading && p.BytesCompleted > 0) stop.Cancel(); }), stop.Token));
        var part = Directory.GetFiles(Cache, "*.part").Single();
        Assert.InRange(new FileInfo(part).Length, 1, zip.Length - 1);
        await downloader.DownloadAndInstallAsync(Target, Cache);
        Assert.True(QwenAsrModel.IsReady(Target));
        Assert.Equal(2, server.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("empty")]
    [InlineData("traversal")]
    [InlineData("absolute")]
    public async Task UnsafeOrIncompleteArchiveIsRejectedBeforeInstallation(string invalid)
    {
        var zip = Archive(invalid);
        Directory.CreateDirectory(Target);
        File.WriteAllText(Path.Combine(Target, "unrelated.txt"), "unchanged");
        using var server = new Handler((_, _) => Response(zip));
        using var client = new HttpClient(server);
        await Assert.ThrowsAsync<InvalidDataException>(() => new ModelDownloader(client, Package(zip)).DownloadAndInstallAsync(Target, Cache));
        Assert.Equal(new[] { "unrelated.txt" }, Directory.GetFiles(Target).Select(Path.GetFileName));
        Assert.False(QwenAsrModel.HasIncompleteInstallation(Target));
        Assert.Empty(Directory.GetDirectories(Cache));
    }

    [Fact]
    public async Task CommitFailureRestoresOriginalFilesAndLeavesUnrelatedData()
    {
        var zip = Archive();
        Directory.CreateDirectory(Target);
        File.WriteAllBytes(Path.Combine(Target, QwenAsrModel.FrontendFile), [91]);
        var locked = Path.Combine(Target, QwenAsrModel.BackendFile);
        File.WriteAllBytes(locked, [92]);
        using var held = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None);
        using var server = new Handler((_, _) => Response(zip));
        using var client = new HttpClient(server);
        await Assert.ThrowsAnyAsync<IOException>(() => new ModelDownloader(client, Package(zip)).DownloadAndInstallAsync(Target, Cache));
        Assert.Equal(new byte[] { 91 }, File.ReadAllBytes(Path.Combine(Target, QwenAsrModel.FrontendFile)));
        Assert.False(File.Exists(Path.Combine(Target, QwenAsrModel.DecoderFile)));
        Assert.False(QwenAsrModel.HasIncompleteInstallation(Target));
    }

    [Fact]
    public async Task InterruptedCommitIsRecoveredBeforeReadinessAndReuse()
    {
        Directory.CreateDirectory(Target);
        var old = Path.Combine(Target, ".capswriter-model-transaction", "old");
        Directory.CreateDirectory(old);
        foreach (var name in QwenAsrModel.Files)
        {
            File.WriteAllBytes(Path.Combine(Target, name), [7]);
            File.WriteAllBytes(Path.Combine(old, name), [42]);
        }
        File.WriteAllText(Path.Combine(Target, QwenAsrModel.InstallationMarkerFileName), JsonSerializer.Serialize(QwenAsrModel.Files));
        Assert.False(QwenAsrModel.IsReady(Target));
        using var server = new Handler((_, _) => throw new InvalidOperationException("Recovered model must be reused"));
        using var client = new HttpClient(server);
        await new ModelDownloader(client).DownloadAndInstallAsync(Target, Cache);
        Assert.True(QwenAsrModel.IsReady(Target));
        Assert.Equal(0, server.Calls);
        foreach (var name in QwenAsrModel.Files)
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(Path.Combine(Target, name)));
    }

    [Fact]
    public void ZeroLengthFilesAndIncompleteMarkerAreNotReady()
    {
        Directory.CreateDirectory(Target);
        foreach (var name in QwenAsrModel.Files) File.WriteAllBytes(Path.Combine(Target, name), [1]);
        Assert.True(QwenAsrModel.IsReady(Target));
        File.WriteAllBytes(Path.Combine(Target, QwenAsrModel.DecoderFile), []);
        Assert.Equal(new[] { QwenAsrModel.DecoderFile }, QwenAsrModel.MissingFiles(Target));
        File.WriteAllText(Path.Combine(Target, QwenAsrModel.InstallationMarkerFileName), "[]");
        Assert.Equal(QwenAsrModel.Files, QwenAsrModel.MissingFiles(Target));
    }

    private void SeedPart(byte[] archive, byte[] part)
    {
        Directory.CreateDirectory(Cache);
        File.WriteAllBytes(Path.Combine(Cache, Package(archive).Sha256 + ".part"), part);
    }

    private static ModelPackage Package(byte[] archive) => new(new Uri("https://example.test/model.zip"),
        Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant());

    private static HttpResponseMessage Response(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    private static HttpResponseMessage Partial(byte[] zip, int offset)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(zip[offset..]) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, zip.Length - 1, zip.Length);
        return response;
    }

    private static byte[] Archive(string? invalid = null, byte[][]? bytes = null)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (int i = 0; i < QwenAsrModel.Files.Count; i++)
            {
                if (invalid == "missing" && i == 2) continue;
                var name = "nested/models/" + QwenAsrModel.Files[i];
                if (i == 0 && invalid == "traversal") name = "../" + QwenAsrModel.Files[i];
                if (i == 0 && invalid == "absolute") name = "C:/" + QwenAsrModel.Files[i];
                using (var stream = zip.CreateEntry(name, CompressionLevel.NoCompression).Open())
                    stream.Write(invalid == "empty" && i == 0 ? [] : (bytes ?? ModelBytes)[i]);
                if (invalid == "duplicate" && i == 0)
                {
                    using var duplicate = zip.CreateEntry("other/" + QwenAsrModel.Files[i], CompressionLevel.NoCompression).Open();
                    duplicate.Write([1]);
                }
            }
        }
        return output.ToArray();
    }

    private sealed class Reports(Action<ModelDownloadProgress> report) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => report(value);
    }

    private sealed class Handler(Func<HttpRequestMessage, int, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(reply(request, ++Calls));
    }
}
