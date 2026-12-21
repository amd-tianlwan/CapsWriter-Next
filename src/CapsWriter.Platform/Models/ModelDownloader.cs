using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using CapsWriter.Asr;

namespace CapsWriter.Platform.Models;

public enum ModelDownloadStage { Downloading, Verifying, Extracting, Installing, Ready }

public sealed record ModelDownloadProgress(ModelDownloadStage Stage, long BytesCompleted = 0, long? TotalBytes = null)
{
    public int? Percent => TotalBytes is > 0 ? (int)Math.Clamp(BytesCompleted * 100.0 / TotalBytes.Value, 0, 100) : null;
}

public sealed record ModelPackage(Uri DownloadUri, string Sha256)
{
    public static ModelPackage Default { get; } = new(
        new Uri("https://github.com/HaujetZhao/CapsWriter-Offline/releases/download/models/Qwen3-ASR-1.7B-q5_k.zip"),
        "f40040fe62a5ef0c09f8699fdbcb30f18bb8ae2bcd515ed4954e1f62b8b0e88f");
}

/// <summary>Acquires a pinned model package; existing compatible models and cloud placeholders are reused.</summary>
public sealed class ModelDownloader
{
    private const int Attempts = 3;
    private const long MaxExpandedBytes = 8L << 30;
    private const string TransactionDirectoryName = ".capswriter-model-transaction";
    private readonly HttpClient _client;
    private readonly ModelPackage _package;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ModelDownloader(HttpClient client, ModelPackage? package = null)
    {
        _client = client;
        _package = package ?? ModelPackage.Default;
        if (!_package.DownloadUri.IsAbsoluteUri || _package.DownloadUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("模型下载地址必须使用 HTTPS。", nameof(package));
        if (_package.Sha256.Length != 64 || !_package.Sha256.All(Uri.IsHexDigit))
            throw new ArgumentException("模型包的 SHA-256 无效。", nameof(package));
    }

    public async Task DownloadAndInstallAsync(string targetDirectory, string cacheDirectory,
        IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default, bool forceDownload = false)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        string? extracted = null;
        try
        {
            targetDirectory = Path.GetFullPath(targetDirectory);
            cacheDirectory = Path.GetFullPath(cacheDirectory);
            RecoverInstallation(targetDirectory);
            if (!forceDownload && QwenAsrModel.IsReady(targetDirectory))
            {
                progress?.Report(new(ModelDownloadStage.Ready));
                return;
            }
            Directory.CreateDirectory(cacheDirectory);
            var stem = Path.Combine(cacheDirectory, _package.Sha256.ToLowerInvariant());
            // A second downloader must not append to the same partial archive concurrently.
            using var cacheLock = new FileStream(stem + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var archive = stem + ".zip";
            if (!File.Exists(archive))
            {
                var part = stem + ".part";
                await DownloadAsync(part, progress, ct).ConfigureAwait(false);
                await VerifyAsync(part, progress, ct).ConfigureAwait(false);
                File.Move(part, archive, overwrite: true);
            }
            else
                await VerifyAsync(archive, progress, ct).ConfigureAwait(false);

            extracted = stem + "." + Guid.NewGuid().ToString("N") + ".extract";
            await ExtractAsync(archive, extracted, progress, ct).ConfigureAwait(false);
            await InstallAsync(extracted, targetDirectory, progress, ct).ConfigureAwait(false);
            progress?.Report(new(ModelDownloadStage.Ready));
        }
        finally
        {
            if (extracted is not null) CleanFiles(extracted);
            _gate.Release();
        }
    }

    private async Task DownloadAsync(string part, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            long offset = File.Exists(part) ? new FileInfo(part).Length : 0;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, _package.DownloadUri);
                request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
                if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
                {
                    if (await HasExpectedHashAsync(part, ct).ConfigureAwait(false)) return;
                    File.Delete(part);
                    throw new IOException("下载缓存不完整，正在重新下载。");
                }
                response.EnsureSuccessStatusCode();
                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var range = response.Content.Headers.ContentRange;
                    if (range is null || range.Unit != "bytes" || range.From != offset || range.To is null
                        || range.To < range.From || (range.Length is { } length && range.To >= length))
                    {
                        File.Delete(part);
                        throw new IOException("下载服务器返回了错误的续传范围。");
                    }
                }
                else
                    offset = 0; // A server that ignores Range sends a complete archive; never append it.

                long? total = response.StatusCode == HttpStatusCode.PartialContent
                    ? response.Content.Headers.ContentRange?.Length
                    : response.Content.Headers.ContentLength;
                if (total is { } size) CheckSpace(Path.GetDirectoryName(part)!, size - offset);
                progress?.Report(new(ModelDownloadStage.Downloading, offset, total));
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(part, offset > 0 ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.Read, 128 << 10, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[128 << 10];
                long done = offset;
                int read;
                while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    progress?.Report(new(ModelDownloadStage.Downloading, done, total));
                }
                await output.FlushAsync(ct).ConfigureAwait(false);
                if (total is { } expected && done != expected)
                    throw new IOException("模型下载尚未完成，正在尝试续传。");
                return;
            }
            catch (Exception ex) when (attempt < Attempts - 1 && !ct.IsCancellationRequested && IsRetryable(ex))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200 * (attempt + 1)), ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsRetryable(Exception ex) => ex is IOException
        || ex is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests }
        || ex is HttpRequestException { StatusCode: { } status } && (int)status >= 500
        || ex is TaskCanceledException;

    private async Task VerifyAsync(string archive, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        progress?.Report(new(ModelDownloadStage.Verifying));
        if (!await HasExpectedHashAsync(archive, ct).ConfigureAwait(false))
        {
            File.Delete(archive);
            throw new InvalidDataException("模型包校验失败，请重试下载。");
        }
    }

    private async Task<bool> HasExpectedHashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 << 10, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var actual = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(actual).Equals(_package.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ExtractAsync(string archive, string extracted, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(archive);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            var path = entry.FullName.Replace('\\', '/');
            if (path.StartsWith('/') || path.Contains(':') || path.Split('/').Contains(".."))
                throw new InvalidDataException("模型压缩包包含无效路径。");
            var name = path.Split('/')[^1];
            if (!QwenAsrModel.Files.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            if (entry.Length <= 0 || !entries.TryAdd(name, entry))
                throw new InvalidDataException("模型压缩包中的文件为空或重复。");
        }
        if (QwenAsrModel.Files.Any(f => !entries.ContainsKey(f)))
            throw new InvalidDataException("模型压缩包缺少必需文件。");
        long total = entries.Values.Sum(e => e.Length), done = 0;
        if (total > MaxExpandedBytes) throw new InvalidDataException("模型压缩包展开后过大。");
        CheckSpace(Path.GetDirectoryName(extracted)!, total);
        Directory.CreateDirectory(extracted);
        progress?.Report(new(ModelDownloadStage.Extracting, 0, total));
        foreach (var name in QwenAsrModel.Files)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[name];
            await using (var input = entry.Open())
            await using (var output = new FileStream(Path.Combine(extracted, name), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 128 << 10, FileOptions.Asynchronous))
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            if (new FileInfo(Path.Combine(extracted, name)).Length != entry.Length)
                throw new InvalidDataException("模型文件解压不完整。");
            done += entry.Length;
            progress?.Report(new(ModelDownloadStage.Extracting, done, total));
        }
    }

    private static async Task InstallAsync(string extracted, string target, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        var transaction = Path.Combine(target, TransactionDirectoryName);
        var prepared = Path.Combine(transaction, "new");
        var backup = Path.Combine(transaction, "old");
        var marker = Path.Combine(target, QwenAsrModel.InstallationMarkerFileName);
        long total = QwenAsrModel.Files.Sum(f => new FileInfo(Path.Combine(extracted, f)).Length);
        CheckSpace(target, total);
        CleanTransaction(target);
        Directory.CreateDirectory(prepared);
        Directory.CreateDirectory(backup);
        try
        {
            progress?.Report(new(ModelDownloadStage.Installing, 0, total));
            long done = 0;
            foreach (var name in QwenAsrModel.Files)
            {
                await using var input = File.OpenRead(Path.Combine(extracted, name));
                await using var output = new FileStream(Path.Combine(prepared, name), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 128 << 10, FileOptions.Asynchronous);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                done += input.Length;
                progress?.Report(new(ModelDownloadStage.Installing, done, total));
            }
            ct.ThrowIfCancellationRequested();
            var original = QwenAsrModel.Files.Where(f => File.Exists(Path.Combine(target, f))).ToArray();
            // The journal is durable before any original file moves. Cancellation waits for this short commit.
            using (var journal = new FileStream(marker + ".part", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(journal, original);
                journal.Flush(flushToDisk: true);
            }
            File.Move(marker + ".part", marker);
            try
            {
                foreach (var name in QwenAsrModel.Files)
                {
                    if (File.Exists(Path.Combine(target, name)))
                        File.Move(Path.Combine(target, name), Path.Combine(backup, name));
                    File.Move(Path.Combine(prepared, name), Path.Combine(target, name));
                }
                File.Delete(marker);
            }
            catch
            {
                RecoverInstallation(target);
                throw;
            }
        }
        finally
        {
            if (!File.Exists(marker))
            {
                File.Delete(marker + ".part");
                CleanTransaction(target);
            }
        }
    }

    internal static void RecoverInstallation(string target)
    {
        var marker = Path.Combine(target, QwenAsrModel.InstallationMarkerFileName);
        if (!File.Exists(marker)) return;
        if (new FileInfo(marker).Length > 16384) throw new InvalidDataException("模型安装恢复信息无效。");
        var original = JsonSerializer.Deserialize<string[]>(File.ReadAllText(marker))
            ?? throw new InvalidDataException("模型安装恢复信息无效。");
        if (original.Any(f => !QwenAsrModel.Files.Contains(f, StringComparer.Ordinal)))
            throw new InvalidDataException("模型安装恢复信息无效。");
        var backup = Path.Combine(target, TransactionDirectoryName, "old");
        foreach (var name in QwenAsrModel.Files)
        {
            var old = Path.Combine(backup, name);
            var current = Path.Combine(target, name);
            if (File.Exists(old)) File.Move(old, current, overwrite: true);
            else if (!original.Contains(name, StringComparer.Ordinal)) File.Delete(current);
        }
        File.Delete(marker);
        CleanTransaction(target);
    }

    private static void CheckSpace(string directory, long needed)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(directory));
        if (root is null || root.StartsWith(@"\\")) return;
        var drive = new DriveInfo(root);
        if (drive.IsReady && drive.AvailableFreeSpace < needed + (16 << 20))
            throw new IOException("磁盘空间不足，请释放空间或选择其他模型目录。");
    }

    private static void CleanTransaction(string target)
    {
        var transaction = Path.Combine(target, TransactionDirectoryName);
        CleanFiles(Path.Combine(transaction, "new"));
        CleanFiles(Path.Combine(transaction, "old"));
        TryDeleteEmpty(transaction);
    }

    private static void CleanFiles(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var name in QwenAsrModel.Files)
        {
            try { File.Delete(Path.Combine(directory, name)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        TryDeleteEmpty(directory);
    }

    private static void TryDeleteEmpty(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: false); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
