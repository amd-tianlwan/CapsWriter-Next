using CapsWriter.Platform.Files;

namespace CapsWriter.Tests;

/// <summary>Bringing down model files before they are loaded (here with ordinary files: placeholders need OneDrive).</summary>
public sealed class OneDriveFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cw-onedrive-" + Guid.NewGuid().ToString("N"));

    public OneDriveFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void DownloadReadsEveryFileThroughAndReportsTheBytes()
    {
        var big = Path.Combine(_dir, "qwen3_asr_llm.gguf");
        var small = Path.Combine(_dir, "qwen3_asr_encoder_frontend.onnx");
        File.WriteAllBytes(big, new byte[10 << 20]);
        File.WriteAllBytes(small, new byte[1000]);
        long total = (10 << 20) + 1000;

        var reports = new List<(long Done, long Total)>();
        OneDriveFiles.Download([big, small], (done, all) => reports.Add((done, all)));

        Assert.All(reports, r => Assert.Equal(total, r.Total));
        Assert.Equal(total, reports[^1].Done);
        Assert.Equal(4, reports.Count);
        Assert.True(reports.Zip(reports.Skip(1)).All(p => p.Second.Done > p.First.Done));
    }

    [Fact]
    public void OrdinaryAndMissingFilesAreNotCloudOnly()
    {
        var file = Path.Combine(_dir, "config.json");
        File.WriteAllText(file, "{}");
        Assert.False(OneDriveFiles.IsCloudOnly(file));
        Assert.False(OneDriveFiles.IsCloudOnly(Path.Combine(_dir, "missing.gguf")));
    }
}
