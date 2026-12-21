using System.Diagnostics;
using CapsWriter.Platform.Output;

namespace CapsWriter.UiTests;

/// <summary>A read-only integration check; deterministic focus decisions live in the unit-test project.</summary>
public sealed class FocusSmokeTests
{
    [Fact]
    public void RealWindowsFocusQueriesHaveABoundedWaitAndNeverThrow()
    {
        var watch = Stopwatch.StartNew();
        var focus = FocusProbe.Inspect(TimeSpan.FromMilliseconds(250));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"focus query took {watch.Elapsed}");
        Assert.True(Enum.IsDefined(focus.Kind));
    }
}
