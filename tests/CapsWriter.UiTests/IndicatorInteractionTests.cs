using System.Diagnostics;

namespace CapsWriter.UiTests;

public sealed class IndicatorInteractionTests
{
    [Fact]
    public void CompletedResultsYieldWithoutBlockingOtherProcessesOrMovingTheirActions()
    {
        Run("--interaction-check", "interaction", 90000, folder =>
        {
            var report = File.ReadAllLines(Path.Combine(folder, "interaction-check.txt"));
            Assert.Contains(report, line => line.Contains("position=BottomCenter") && line.Contains("cross-process=True"));
            Assert.Contains(report, line => line.Contains("position=TopCenter") && line.Contains("gap-through=True"));
            Assert.Contains("animations=True; dismissal-deadline=True; desktop-input=False", report);
            Assert.NotEmpty(Directory.GetFiles(folder, "*-normal.png"));
            Assert.NotEmpty(Directory.GetFiles(folder, "*-avoiding.png"));
        });
    }

    [Fact]
    public void TrayMenusAreOpaqueInBothThemesAndAccessibilityModes()
    {
        Run("--tray-menu-check", "tray-menu", 60000, folder =>
        {
            var report = File.ReadAllLines(Path.Combine(folder, "tray-menu-check.txt"));
            foreach (string theme in new[] { "Light", "Dark" })
                Assert.Contains(report, line => line.Contains(theme) && line.Contains("alpha=255"));
            foreach (string theme in new[] { "light", "dark" })
            foreach (int scale in new[] { 125, 200 })
                Assert.True(new FileInfo(Path.Combine(folder, $"tray-pattern-{theme}-{scale}.png")).Length > 1000);
        });
    }

    private static void Run(string command, string name, int timeout, Action<string> verify)
    {
        string home = SettingsApp.NewHome();
        string folder = Path.Combine(home, name);
        var start = new ProcessStartInfo(SettingsApp.ExePath) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(command);
        start.ArgumentList.Add(folder);
        start.Environment["CAPSWRITER_HOME"] = home;
        try
        {
            using var process = Process.Start(start)!;
            if (!process.WaitForExit(timeout))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
                Assert.Fail($"{command} did not finish in its isolated process.");
            }
            string error = Path.Combine(folder, name + "-error.txt");
            Assert.False(File.Exists(error), File.Exists(error) ? File.ReadAllText(error) : "");
            Assert.Equal(0, process.ExitCode);
            verify(folder);
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("CAPSWRITER_UI_ARTIFACTS") is { Length: > 0 } artifacts && Directory.Exists(folder))
            {
                string destination = Path.Combine(artifacts, name);
                Directory.CreateDirectory(destination);
                foreach (string file in Directory.GetFiles(folder))
                    File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            }
            Directory.Delete(home, recursive: true);
        }
    }
}
