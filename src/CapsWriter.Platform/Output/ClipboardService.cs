using System.Collections.Concurrent;
using System.Text;
using WinFormsClipboard = System.Windows.Forms.Clipboard;
using WinFormsDataObject = System.Windows.Forms.DataObject;

namespace CapsWriter.Platform.Output;

/// <summary>What a copy put on the clipboard; <paramref name="WholeLine"/>: an editor copied the line because nothing was selected.</summary>
public sealed record CopiedText(string Text, bool WholeLine);

/// <summary>The clipboard as reading the selection needs it (a fake in tests).</summary>
public interface IClipboardAccess
{
    Task<object?> SnapshotAsync();
    Task RestoreAsync(object? snapshot);
    Task RestoreIfUnchangedAsync(object? snapshot, uint sequence) => SequenceNumber == sequence ? RestoreAsync(snapshot) : Task.CompletedTask;
    Task SetTextAsync(string text);
    async Task<uint> SetTextTrackedAsync(string text) { await SetTextAsync(text).ConfigureAwait(false); return SequenceNumber; }
    Task<CopiedText> ReadCopiedAsync();
    uint SequenceNumber { get; }
}

/// <summary>Clipboard access on a dedicated STA thread (the OLE clipboard requires one).</summary>
public sealed class ClipboardService : IClipboardAccess, IDisposable
{
    /// <summary>Formats editors add when Ctrl+C without a selection copied the whole line (Visual Studio).</summary>
    private static readonly string[] LineCopyFormats = ["MSDEVLineSelect", "VisualStudioEditorOperationsLineCutCopyClipboardTag"];

    /// <summary>
    /// Formats that keep a clipboard change out of the clipboard history (Win+V), the cloud clipboard and clipboard
    /// managers: the first by its presence, the other two by a zero DWORD.
    /// </summary>
    internal static readonly string[] TransientFormats =
        ["ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"];

    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _thread;

    /// <summary>
    /// Marks what passes through the clipboard only for a paste: the staged result would otherwise fill the history
    /// with dictations, and the restored content would appear there a second time.
    /// </summary>
    internal static WinFormsDataObject Transient(WinFormsDataObject data)
    {
        foreach (var format in TransientFormats)
            data.SetData(format, false, new MemoryStream(new byte[sizeof(uint)]));
        return data;
    }

    /// <summary>The text of a paste as it is put on the clipboard.</summary>
    internal static WinFormsDataObject StagedText(string text) =>
        Transient(new WinFormsDataObject(System.Windows.Forms.DataFormats.UnicodeText, text));

    public Action<string>? Log { get; set; }

    private void Audit(string operation, uint before, int? characters = null) =>
        ClipboardAudit.Write(Log, operation, before, SequenceNumber, characters);

    public ClipboardService()
    {
        _thread = new Thread(() =>
        {
            foreach (var action in _work.GetConsumingEnumerable())
                action();
        })
        { IsBackground = true, Name = "clipboard" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private Task<T> Run<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            try
            {
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    /// <summary>A copy of everything readable on the clipboard (text, images, files, rich text...).</summary>
    public Task<object?> SnapshotAsync() => Run<object?>(() =>
    {
        uint before = SequenceNumber;
        var source = WinFormsClipboard.GetDataObject();
        if (source is null)
            return null;
        var copy = new WinFormsDataObject();
        int formats = 0;
        foreach (var format in source.GetFormats(false))
        {
            try
            {
                if (source.GetData(format, false) is { } data)
                {
                    copy.SetData(format, false, data);
                    formats++;
                }
            }
            catch (Exception)
            {
            }
        }
        Audit("selection-snapshot", before);
        return formats > 0 ? copy : null;
    });

    public Task RestoreAsync(object? snapshot) => Run(() =>
    {
        uint before = SequenceNumber;
        if (snapshot is WinFormsDataObject data)
            WinFormsClipboard.SetDataObject(Transient(data), true, 20, 50);
        else
            WinFormsClipboard.Clear();
        Audit("restore-snapshot", before);
        return true;
    });

    public Task RestoreIfUnchangedAsync(object? snapshot, uint sequence) => Run(() =>
    {
        uint before = SequenceNumber;
        if (SequenceNumber == sequence)
        {
            if (snapshot is WinFormsDataObject data)
                WinFormsClipboard.SetDataObject(Transient(data), true, 20, 50);
            else
                WinFormsClipboard.Clear();
            Audit("restore-snapshot", before);
        }
        else
            Audit("restore-skipped-new-owner", before);
        return true;
    });

    /// <summary>Puts text on the clipboard; another app holding it open for a moment is waited out for about a second.</summary>
    public Task SetTextAsync(string text) => Run(() =>
    {
        uint before = SequenceNumber;
        WinFormsClipboard.SetDataObject(new WinFormsDataObject(System.Windows.Forms.DataFormats.UnicodeText, text), true, 20, 50);
        Audit("copy-result", before, text.Length);
        return true;
    });

    public Task<uint> SetTextTrackedAsync(string text) => Run(() =>
    {
        uint before = SequenceNumber;
        WinFormsClipboard.SetDataObject(StagedText(text), true, 20, 50);
        Audit("paste-staging", before, text.Length);
        return SequenceNumber;
    });

    public Task<string> GetTextAsync() => Run(() => WinFormsClipboard.ContainsText() ? WinFormsClipboard.GetText() : "");

    /// <summary>The text of what was just copied, and whether an editor copied a whole line because nothing was selected.</summary>
    public Task<CopiedText> ReadCopiedAsync() => Run(() =>
    {
        var data = WinFormsClipboard.GetDataObject();
        if (data is null)
            return new CopiedText("", false);
        var text = data.GetData(System.Windows.Forms.DataFormats.UnicodeText, false) as string ?? "";
        var formats = data.GetFormats(false);
        bool line = formats.Any(f => LineCopyFormats.Contains(f, StringComparer.Ordinal))
            || formats.Where(f => f.Contains("Web Custom", StringComparison.OrdinalIgnoreCase) || f == "vscode-editor-data").Any(f => FromEmptySelection(data, f));
        return new CopiedText(text, line);
    });

    /// <summary>
    /// VS Code and its forks (Cursor) mark a line copied without a selection in their "vscode-editor-data" metadata, which
    /// Chromium keeps in its custom data format as UTF-16.
    /// </summary>
    private static bool FromEmptySelection(System.Windows.Forms.IDataObject data, string format)
    {
        try
        {
            byte[]? bytes = data.GetData(format, false) switch
            {
                MemoryStream stream => stream.ToArray(),
                string s => Encoding.Unicode.GetBytes(s),
                _ => null,
            };
            if (bytes is null)
                return false;
            const string marker = "\"isFromEmptySelection\":true";
            return Encoding.Unicode.GetString(bytes).Contains(marker, StringComparison.Ordinal)
                || Encoding.UTF8.GetString(bytes).Contains(marker, StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Sequence number that changes whenever the clipboard content changes.</summary>
    public uint SequenceNumber => GetClipboardSequenceNumber();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public void Dispose()
    {
        _work.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(2));
        _work.Dispose();
    }
}
