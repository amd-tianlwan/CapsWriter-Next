using System;
using System.IO;
using CapsWriter.Core.Logging;
using Microsoft.Win32;

namespace CapsWriter.App.Services;

/// <summary>Starts the app with Windows through HKCU\...\Run (per user, no admin rights needed).</summary>
internal static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "CapsWriter-Next";

    /// <summary>
    /// Development builds run from bin\ with the native DLLs beside them, and test instances use their own data folder
    /// (CAPSWRITER_HOME); only the published exe of the real install registers itself.
    /// </summary>
    public static bool IsPublishedBuild => !File.Exists(Path.Combine(AppContext.BaseDirectory, "llama.dll"))
        && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CAPSWRITER_HOME"));

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string value && value.Contains(Environment.ProcessPath ?? "", StringComparison.OrdinalIgnoreCase);
    }

    public static void Apply(bool enabled)
    {
        if (!IsPublishedBuild)
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled)
                key.SetValue(ValueName, $"\"{Environment.ProcessPath}\" --autostart");
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Updating autostart failed: {ex.Message}");
        }
    }
}
