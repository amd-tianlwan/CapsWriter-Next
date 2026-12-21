using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CapsWriter.App.Interop;
using CapsWriter.Core.Output;

namespace CapsWriter.App.Indicator;

public partial class IndicatorWindow
{
    private static readonly DependencyPropertyDescriptor WindowOpacityDescriptor =
        DependencyPropertyDescriptor.FromProperty(OpacityProperty, typeof(Window));
    private readonly DispatcherTimer _pointerTimer = new(TimerPriority) { Interval = TimeSpan.FromMilliseconds(IndicatorPointerAvoidance.PollMilliseconds) };
    private readonly IndicatorPointerAvoidance _pointerAvoidance = new();
    private IndicatorActionsWindow? _actionsWindow;
    private bool _trackingInteractions, _syncingActions;

    internal IndicatorPoint? DiagnosticPointer { get; set; }
    internal bool IsPointerAvoiding => _pointerAvoidance.IsAvoiding;
    internal bool PointerPolling => _pointerTimer.IsEnabled;
    internal double BodyOpacity => BodyLayer.Opacity;
    internal double ActionsOpacity => _actionsWindow?.IsVisible == true ? _actionsWindow.Opacity : 0;
    internal nint ActionsHandle => _actionsWindow is null ? 0 : new WindowInteropHelper(_actionsWindow).Handle;
    internal FrameworkElement? ActionsVisual => _actionsWindow?.Content as FrameworkElement;
    internal Rect CopyScreenBounds => _actionsWindow?.IsVisible == true ? ScreenBounds(_active.CopyBounds(this)) : Rect.Empty;
    internal Rect DismissScreenBounds => _actionsWindow?.IsVisible == true ? ScreenBounds(_active.DismissBounds(this)) : Rect.Empty;
    internal Rect BodyScreenBounds => _visible ? ScreenBounds(new Rect(18, 18,
        Math.Max(0, ActualWidth - 36), Math.Max(0, ActualHeight - 36))) : Rect.Empty;

    private void InitializeInteraction()
    {
        _pointerTimer.Tick += (_, _) => RefreshPointerAvoidance();
        WindowOpacityDescriptor.AddValueChanged(this, WindowOpacityChanged);
        IsVisibleChanged += (_, _) => { if (!IsVisible) _actionsWindow?.Hide(); };
        Closed += (_, _) =>
        {
            StopInteractionTracking();
            WindowOpacityDescriptor.RemoveValueChanged(this, WindowOpacityChanged);
            _actionsWindow?.Close();
            _actionsWindow = null;
        };
    }

    private void ResetInteraction()
    {
        _pointerTimer.Stop();
        _pointerAvoidance.Reset();
        BodyLayer.BeginAnimation(OpacityProperty, null);
        _opacityRuns.Remove(BodyLayer);
        BodyLayer.Opacity = 1;
        _actionsWindow?.Hide();
    }

    private void StartInteractionTracking()
    {
        if (!_trackingInteractions)
        {
            CompositionTarget.Rendering += RenderInteraction;
            _trackingInteractions = true;
        }
        SyncActionsWindow();
        if (_presentation.State is IndicatorVisualState.Result or IndicatorVisualState.Copied)
        {
            RefreshPointerAvoidance();
            _pointerTimer.Start();
        }
    }

    private void StopInteractionTracking()
    {
        _pointerTimer.Stop();
        _pointerAvoidance.Reset();
        if (_trackingInteractions) CompositionTarget.Rendering -= RenderInteraction;
        _trackingInteractions = false;
        _actionsWindow?.Hide();
    }

    private void WindowOpacityChanged(object? sender, EventArgs args) => SyncActionsWindow();
    private void RenderInteraction(object? sender, EventArgs args) => SyncActionsWindow();

    private Rect ScreenBounds(Rect bounds)
    {
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 || new WindowInteropHelper(this).Handle == 0)
            return Rect.Empty;
        return new Rect(PointToScreen(bounds.TopLeft), PointToScreen(bounds.BottomRight));
    }

    private static IndicatorArea? Area(Rect bounds)
    {
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) return null;
        int left = (int)Math.Round(bounds.Left), top = (int)Math.Round(bounds.Top);
        return new(left, top, Math.Max(1, (int)Math.Round(bounds.Right) - left), Math.Max(1, (int)Math.Round(bounds.Bottom) - top));
    }

    internal void RefreshPointerAvoidance()
    {
        if (!_visible || _presentation.State is not (IndicatorVisualState.Result or IndicatorVisualState.Copied))
        {
            _pointerTimer.Stop();
            _pointerAvoidance.Reset();
            return;
        }
        IndicatorPoint pointer;
        if (DiagnosticPointer is { } diagnostic) pointer = diagnostic;
        else
        {
            if (!Win32.GetCursorPos(out var cursor)) return;
            pointer = new(cursor.X, cursor.Y);
        }
        SyncActionsWindow();
        bool previous = _pointerAvoidance.IsAvoiding;
        bool avoiding = _pointerAvoidance.Update(_presentation.State, pointer, Area(BodyScreenBounds) ?? default,
            Area(CopyScreenBounds), Area(DismissScreenBounds), VisualTreeHelper.GetDpi(this).DpiScaleX);
        double opacity = avoiding ? 0 : 1;
        if (previous == avoiding && (Animations || Math.Abs(BodyLayer.Opacity - opacity) < 0.001)) return;
        int milliseconds = !Animations ? 0 : avoiding
            ? IndicatorPointerAvoidance.EnterMilliseconds : IndicatorPointerAvoidance.ExitMilliseconds;
        long generation = _presentation.Generation;
        AnimateOpacity(BodyLayer, opacity, milliseconds,
            applyCompletion: apply => _presentation.ApplyIfCurrent(generation, apply));
    }

    private void SyncActionsWindow()
    {
        if (_syncingActions) return;
        _syncingActions = true;
        try
        {
            double opacity = Math.Clamp(Opacity * _active.Opacity, 0, 1);
            if (!_visible || !IsVisible || opacity <= 0.001 || (!_active.CanCopy && !_active.CanDismiss)
                || !_active.CopyFits(ContentLayers) || !_active.DismissFits(ContentLayers))
            {
                _actionsWindow?.Hide();
                return;
            }
            var bounds = ScreenBounds(_active.ActionBounds(this));
            if (bounds.IsEmpty) { _actionsWindow?.Hide(); return; }
            if (_actionsWindow is null)
            {
                _actionsWindow = new IndicatorActionsWindow { Owner = this };
                _actionsWindow.CopyRequested += () =>
                {
                    if (IsCurrentResult(_presentation.Generation) && _active.CanCopy) CopyRequested?.Invoke();
                };
                _actionsWindow.DismissRequested += DismissResult;
            }
            _actionsWindow.Configure(_active.CanCopy, _active.CanDismiss, _active.CopyLabel);
            new WindowInteropHelper(_actionsWindow).EnsureHandle();
            int x = (int)Math.Round(bounds.Left), y = (int)Math.Round(bounds.Top);
            int width = Math.Max(1, (int)Math.Round(bounds.Right) - x), height = Math.Max(1, (int)Math.Round(bounds.Bottom) - y);
            Win32.SetBounds(_actionsWindow, x, y, width, height);
            _actionsWindow.Opacity = opacity;
            if (!_actionsWindow.IsVisible) _actionsWindow.Show();
            Win32.SetBounds(_actionsWindow, x, y, width, height);
        }
        finally { _syncingActions = false; }
    }

    /// <summary>Each condition that keeps the detached controls hidden, for a diagnostic that waited for them in vain.</summary>
    internal string DescribeActionsForDiagnostics() =>
        $"(state={_presentation.State}, shown={_visible}/{IsVisible}, opacity={Opacity:F2}*{_active.Opacity:F2}, " +
        $"buttons={_active.CanCopy}/{_active.CanDismiss}, fit={_active.CopyFits(ContentLayers)}/{_active.DismissFits(ContentLayers)}, " +
        $"bounds={ScreenBounds(_active.ActionBounds(this))}, polling={_pointerTimer.IsEnabled})";

    internal void InvokeCopyActionForDiagnostics() => _actionsWindow?.InvokeCopy();
    internal void InvokeDismissActionForDiagnostics() => _actionsWindow?.InvokeDismiss();

    private void SnapInteractionAnimations()
    {
        BodyLayer.BeginAnimation(OpacityProperty, null);
        _opacityRuns.Remove(BodyLayer);
        BodyLayer.Opacity = _pointerAvoidance.IsAvoiding ? 0 : 1;
        SyncActionsWindow();
    }
}
