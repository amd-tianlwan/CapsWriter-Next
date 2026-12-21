using System.Diagnostics;
using System.Text.Json;

namespace CapsWriter.UiTests;

public sealed class IndicatorWindowTests
{
    [Fact]
    public void FirstVisibleFrameAndInterruptedTransitionsStayAtTheirAnchor()
    {
        var home = SettingsApp.NewHome();
        try
        {
            var image = Path.Combine(home, "indicator.png");
            var start = new ProcessStartInfo(SettingsApp.ExePath) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--indicator-sample");
            start.ArgumentList.Add(image);
            start.Environment["CAPSWRITER_HOME"] = home;
            using var process = Process.Start(start)!;
            Assert.True(process.WaitForExit(60_000), "indicator rendering did not finish");
            Assert.False(File.Exists(image + ".error.txt"), File.Exists(image + ".error.txt") ? File.ReadAllText(image + ".error.txt") : "");
            using var report = JsonDocument.Parse(File.ReadAllText(image + ".frames.json"));
            var frames = report.RootElement.EnumerateArray().ToArray();
            Assert.NotEmpty(frames);
            Assert.All(frames, frame =>
            {
                Assert.InRange(Math.Abs(frame.GetProperty("X").GetInt32() - frame.GetProperty("ExpectedX").GetInt32()), 0, 1);
                Assert.InRange(Math.Abs(frame.GetProperty("Y").GetInt32() - frame.GetProperty("ExpectedY").GetInt32()), 0, 1);
                Assert.True(frame.GetProperty("Layers").GetInt32() >= 1);
                Assert.InRange(frame.GetProperty("ContentOpacity").GetDouble(), 0.97, 1.03);
            });
            Assert.Contains(frames, f => f.GetProperty("State").GetString() == "Recording" && f.GetProperty("Elapsed").GetString() == "0:07");
            Assert.Contains(frames, f => f.GetProperty("State").GetString() == "Busy");
            Assert.Contains(frames, f => f.GetProperty("State").GetString() == "Result");
            Assert.Contains(frames, f => f.GetProperty("State").GetString() == "Result"
                && Math.Abs(f.GetProperty("HeightDip").GetDouble() - 144) < 0.5
                && f.GetProperty("ResultLength").GetInt32() > 100
                && f.GetProperty("ResultHeight").GetDouble() <= 44.5
                && f.GetProperty("CopyFits").GetBoolean());
            Assert.Contains(frames, f => f.GetProperty("State").GetString() == "Result" && f.GetProperty("CanDismiss").GetBoolean());
            Assert.All(frames.Where(f => f.GetProperty("State").GetString() is "Recording" or "Busy"),
                f => Assert.False(f.GetProperty("CanDismiss").GetBoolean()));
            Assert.All(frames.Where(f => !f.GetProperty("SizeAnimating").GetBoolean()),
                f => Assert.True(f.GetProperty("DismissFits").GetBoolean()));
            Assert.Equal(1, frames[^1].GetProperty("Layers").GetInt32());
            foreach (var suffix in new[] { "first", "recording", "middle", "result", "interrupted", "copied", "error", "top" })
                Assert.True(new FileInfo(Path.Combine(home, "indicator-" + suffix + ".png")).Length > 1000);
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("CAPSWRITER_INDICATOR_ARTIFACTS") is { Length: > 0 } artifacts)
            {
                Directory.CreateDirectory(artifacts);
                foreach (var file in Directory.EnumerateFiles(home, "indicator*"))
                    File.Copy(file, Path.Combine(artifacts, Path.GetFileName(file)), overwrite: true);
            }
            Directory.Delete(home, true);
        }
    }
}
