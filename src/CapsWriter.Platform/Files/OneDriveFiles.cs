using CapsWriter.Core.Logging;

namespace CapsWriter.Platform.Files;

/// <summary>
/// The app, its model and its data live in the OneDrive folder. Pinning keeps them on this computer; on a new computer
/// they first arrive as cloud placeholders, which <see cref="Download"/> brings down before they are needed.
/// </summary>
public static class OneDriveFiles
{
    private const FileAttributes Pinned = (FileAttributes)0x00080000;
    private const FileAttributes Unpinned = (FileAttributes)0x00100000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>Marks the files "Always keep on this device" (no effect outside OneDrive).</summary>
    public static void Pin(string directory)
    {
        if (!Directory.Exists(directory))
            return;
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
                SetPinned(path);
            SetPinned(directory);
        }
        catch (Exception ex)
        {
            FileLog.Debug($"Pinning {directory} failed: {ex.Message}");
        }
    }

    public static void PinFile(string path)
    {
        try
        {
            if (File.Exists(path))
                SetPinned(path);
        }
        catch (Exception ex)
        {
            FileLog.Debug($"Pinning {path} failed: {ex.Message}");
        }
    }

    private static void SetPinned(string path)
    {
        var attributes = File.GetAttributes(path);
        var wanted = (attributes | Pinned) & ~Unpinned;
        if (wanted != attributes)
            File.SetAttributes(path, wanted);
    }

    /// <summary>Whether a file is only a cloud placeholder (reading it triggers a download).</summary>
    public static bool IsCloudOnly(string path) =>
        File.Exists(path) && (File.GetAttributes(path) & RecallOnDataAccess) != 0;

    /// <summary>
    /// Reads the files through once, so OneDrive downloads the cloud-only ones now: a pinned file otherwise waits in
    /// OneDrive's background queue (behind a whole new computer's sync), and the model load, which maps the files, waits
    /// with it. Reports the bytes read so far and the total; OneDrive may hand over a file only once all of it arrived.
    /// </summary>
    public static void Download(IReadOnlyList<string> paths, Action<long, long> progress)
    {
        long total = 0, done = 0;
        foreach (var path in paths)
            total += new FileInfo(path).Length;
        var buffer = new byte[4 << 20];
        foreach (var path in paths)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                done += n;
                progress(done, total);
            }
        }
    }

    /// <summary>Hydrates setup files without blocking the UI and allows an interrupted setup to close.</summary>
    public static async Task DownloadAsync(IReadOnlyList<string> paths, Action<long, long> progress, CancellationToken cancellation = default)
    {
        long total = paths.Sum(p => new FileInfo(p).Length), done = 0;
        var buffer = new byte[4 << 20];
        foreach (var path in paths)
        {
            cancellation.ThrowIfCancellationRequested();
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                done += count;
                progress(done, total);
            }
        }
    }
}
