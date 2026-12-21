using System;
using System.Windows;
using System.Windows.Interop;
using CapsWriter.App.Interop;

namespace CapsWriter.App.Indicator;

internal partial class IndicatorActionsWindow : Window
{
    internal IndicatorActionsWindow()
    {
        InitializeComponent();
        Actions.UseDetachedSurface();
        Actions.CopyRequested += () => CopyRequested?.Invoke();
        Actions.DismissRequested += () => DismissRequested?.Invoke();
        SourceInitialized += (_, _) =>
        {
            Win32.MakeOverlay(this, clickThrough: false);
            Win32.SetClickThrough(this, clickThrough: false);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
        };
    }

    internal event Action? CopyRequested;
    internal event Action? DismissRequested;

    internal void Configure(bool copy, bool dismiss, string copyLabel)
    {
        Actions.CopyVisible = copy;
        Actions.DismissVisible = dismiss;
        Actions.CopyLabel = copyLabel;
    }

    internal void InvokeCopy() => Actions.InvokeCopy();
    internal void InvokeDismiss() => Actions.InvokeDismiss();

    private static nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != 0x0021) return 0;
        handled = true;
        return 3;
    }
}
