namespace CapsWriter.Platform.Practice;

/// <summary>Only the latest still-allowed request may start after asynchronous model preparation.</summary>
public sealed class PracticeStartGate
{
    private long _generation;

    /// <summary>Revokes pending starts without waiting for preparation to finish.</summary>
    public void Cancel() => Interlocked.Increment(ref _generation);

    public async Task<bool> TryStartAsync(Func<Task<bool>> prepare, Func<bool> allowed, Action start)
    {
        ArgumentNullException.ThrowIfNull(prepare);
        ArgumentNullException.ThrowIfNull(allowed);
        ArgumentNullException.ThrowIfNull(start);
        long generation = Interlocked.Increment(ref _generation);
        // Keep the caller's UI context: readiness and focus are checked immediately before starting capture.
        if (!await prepare()) return false;
        if (generation != Volatile.Read(ref _generation) || !allowed()
            || generation != Volatile.Read(ref _generation)) return false;
        start();
        return true;
    }
}
