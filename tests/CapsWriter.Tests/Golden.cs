using System.Text.Json;

namespace CapsWriter.Tests;

/// <summary>Reference data for synthetic examples and regression tests.</summary>
internal static class Golden
{
    public static string Dir => Path.Combine(AppContext.BaseDirectory, "Golden");

    public static JsonElement Load(string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, name)));
        return doc.RootElement.Clone();
    }

    public static string Str(this JsonElement e, string name) => e.GetProperty(name).GetString() ?? "";

    /// <summary>Runs every case and reports all mismatches at once (up to a limit) instead of stopping at the first.</summary>
    public static void AssertAll<T>(IEnumerable<T> cases, Func<T, (string Expected, string Actual, string Label)> check, int maxReported = 15)
    {
        var failures = new List<string>();
        int total = 0;
        foreach (var c in cases)
        {
            total++;
            string expected, actual, label;
            try
            {
                (expected, actual, label) = check(c);
            }
            catch (Exception ex)
            {
                failures.Add($"exception for case {total}: {ex.GetType().Name}: {ex.Message}");
                continue;
            }
            if (expected != actual)
                failures.Add($"{label}\n    expected: {expected}\n    actual:   {actual}");
        }
        Assert.True(failures.Count == 0,
            $"{failures.Count}/{total} cases differ:\n" + string.Join("\n", failures.Take(maxReported)));
    }
}
