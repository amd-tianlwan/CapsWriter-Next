using CapsWriter.Platform.Files;

namespace CapsWriter.Tests;

/// <summary>Ordinary-file boundaries only; cloud-placeholder hydration requires a real OneDrive integration check.</summary>
public sealed class OneDriveDownloadBoundaryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cw-download-boundary-" + Guid.NewGuid().ToString("N"));
    public OneDriveDownloadBoundaryTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void MissingModelFileFailsBeforeReportingAnyCompletedDownload()
    {
        var existing = Path.Combine(_directory, "encoder.onnx");
        File.WriteAllBytes(existing, [1, 2, 3]);
        int reports = 0;
        Assert.Throws<FileNotFoundException>(() => OneDriveFiles.Download([existing, Path.Combine(_directory, "missing.gguf")], (_, _) => reports++));
        Assert.Equal(0, reports);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(existing));
    }

    [Fact]
    public void CancellationFromTheProgressCallbackPropagatesAndReleasesTheFile()
    {
        var file = Path.Combine(_directory, "model.gguf");
        File.WriteAllBytes(file, new byte[5 << 20]);
        using var stop = new CancellationTokenSource();
        long readBeforeCancellation = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => OneDriveFiles.Download([file], (done, _) =>
        {
            readBeforeCancellation = done;
            stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
        }));
        Assert.InRange(readBeforeCancellation, 1, (5 << 20) - 1);
        using (var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(5 << 20, exclusive.Length);
        long completed = 0;
        OneDriveFiles.Download([file], (done, _) => completed = done);
        Assert.Equal(5 << 20, completed);
    }

    [Fact]
    public void EmptyDownloadHasNoWorkAndDoesNotInventProgress()
    {
        int reports = 0;
        OneDriveFiles.Download([], (_, _) => reports++);
        Assert.Equal(0, reports);
    }

    [Fact]
    public async Task AsyncHydrationReportsAllBytesAndReleasesHandles()
    {
        var first = Path.Combine(_directory, "first.onnx");
        var second = Path.Combine(_directory, "second.gguf");
        await File.WriteAllBytesAsync(first, new byte[5 << 20]);
        await File.WriteAllBytesAsync(second, [1, 2, 3]);
        long completed = 0, total = 0;
        await OneDriveFiles.DownloadAsync([first, second], (done, size) => (completed, total) = (done, size));
        Assert.Equal((5 << 20) + 3, completed);
        Assert.Equal(completed, total);
        using var exclusive = new FileStream(first, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(5 << 20, exclusive.Length);
    }

    [Fact]
    public async Task AsyncHydrationCancellationStopsFurtherReadsAndPreservesTheModel()
    {
        var file = Path.Combine(_directory, "model.onnx");
        await File.WriteAllBytesAsync(file, new byte[5 << 20]);
        using var stop = new CancellationTokenSource();
        int reports = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OneDriveFiles.DownloadAsync([file], (_, _) =>
        {
            reports++;
            stop.Cancel();
        }, stop.Token));
        Assert.Equal(1, reports);
        using var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(5 << 20, exclusive.Length);
    }
}
