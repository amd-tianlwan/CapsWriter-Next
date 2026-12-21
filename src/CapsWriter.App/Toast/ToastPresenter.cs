using System.Collections.Generic;
using System.Windows.Threading;

namespace CapsWriter.App.Toast;

/// <summary>Shows notification cards (learning results, configuration errors) on the UI thread, newest at the bottom.</summary>
internal sealed class ToastPresenter(Dispatcher ui)
{
    private readonly List<ToastWindow> _open = [];

    public void Notify(string text, bool error = false, int durationMs = 6000) => ui.BeginInvoke(() =>
    {
        var window = new ToastWindow();
        window.Configure(text, error);
        window.Closed += (_, _) =>
        {
            _open.Remove(window);
            Layout();
        };
        _open.Add(window);
        window.ShowAt(0, durationMs);
        Layout();
    });

    /// <summary>Stacks the open cards upwards from the bottom right corner.</summary>
    private void Layout()
    {
        int offset = 0;
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            _open[i].MoveTo(offset);
            offset += _open[i].PixelHeight;
        }
    }
}
