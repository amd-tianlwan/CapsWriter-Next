using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CapsWriter.App.Interop;
using CapsWriter.App.Services;
using CapsWriter.Core.Config;
using CapsWriter.Core.Output;

namespace CapsWriter.App.Indicator;

/// <summary>A nonactivating capsule with a monitor anchor fixed for the lifetime of a recording.</summary>
public partial class IndicatorWindow : Window
{
    /// <summary>
    /// While a still capsule has per-frame handlers attached (the glass backing, the detached buttons), the
    /// dispatcher delivers timers of the default Background priority up to a second late. Loaded is the lowest
    /// priority that stays punctual, and it still runs after layout and rendering.
    /// </summary>
    internal const DispatcherPriority TimerPriority = DispatcherPriority.Loaded;
    private readonly DispatcherTimer _hideTimer = new(TimerPriority);
    private readonly DispatcherTimer _busyTimer = new(TimerPriority);
    private readonly IndicatorBusyDelay _busyDelay = new();
    private readonly IndicatorDismissal _dismissal = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly IndicatorMotion _widthMotion = new(240);
    private readonly IndicatorMotion _heightMotion = new(80);
    private readonly IndicatorPresentation _presentation = new();
    private bool _visible, _positioning, _widthAnimating, _advancingSize, _fadingOut;
    private TimeSpan? _lastWidthFrame;
    private readonly IndicatorAnchor _anchor = new();
    private IndicatorArea _area;
    private CapsuleView _active;
    private double _naturalWidth, _naturalHeight;
    private double _sizeFromHeight = 80, _sizeStartedMilliseconds;
    private long _contentGeneration;
    private readonly Dictionary<UIElement, long> _fades = new();
    private readonly Dictionary<UIElement, long> _opacityRuns = new();
    private long _opacityGeneration;
    private IndicatorPosition _position = IndicatorPosition.BottomCenter;
    internal bool? DiagnosticAnimations { get; set; }
    /// <summary>Diagnostics that inspect a result at the machine's own pace switch its dismissal off.</summary>
    internal bool DiagnosticDismissal { get; set; } = true;
    private bool Animations => DiagnosticAnimations ?? SystemParameters.ClientAreaAnimation;

    public IndicatorPosition Position
    {
        get => _position;
        set { _position = value; Reposition(); }
    }

    public event Action? CopyRequested;
    internal System.Windows.Forms.Screen? DiagnosticMonitor { get; set; }
    internal long PresentationGeneration => _presentation.Generation;
    internal bool IsCurrentResult(long generation) => _visible && _presentation.IsCurrent(generation)
        && _presentation.State is IndicatorVisualState.Result or IndicatorVisualState.Copied;

    internal IndicatorFrame InspectFrame()
    {
        var bounds = Win32.PixelBounds(this);
        var backing = GlassDiagnostics.InspectBacking(this);
        var dpi = VisualTreeHelper.GetDpi(this);
        double contentAnchorError = 0;
        if (_active.IsArrangeValid && _active.Opacity > 0.01 && _naturalWidth > 0)
        {
            var origin = _active.ContentOrigin(this);
            var target = IndicatorLayout.Place(_area, (int)Math.Round((_naturalWidth + 36) * dpi.DpiScaleX),
                (int)Math.Round((_naturalHeight + 36) * dpi.DpiScaleY), Position);
            contentAnchorError = Math.Max(Math.Abs(bounds.Left + origin.X * dpi.DpiScaleX - target.X - Math.Round(19 * dpi.DpiScaleX)),
                Math.Abs(bounds.Top + origin.Y * dpi.DpiScaleY - target.Y - Math.Round(19 * dpi.DpiScaleY)));
        }
        var expected = IndicatorLayout.Place(_area, bounds.Width, bounds.Height, Position);
        return new(_presentation.State.ToString(), bounds.Left, bounds.Top, bounds.Width, bounds.Height,
            expected.X, expected.Y, Opacity, VisualTreeHelper.GetDpi(this).DpiScaleX, _active.ElapsedText,
            _active.WaveTotalHeight, _active.SpinnerStarts, ContentLayers.Children.Count, _naturalWidth, Width,
            ContentLayers.Children.OfType<CapsuleView>().Sum(c => c.Opacity), _busyDelay.IsPending, _active.CopyFits(ContentLayers),
            _naturalHeight, Height, _active.ResultText.Length, _active.ResultHeight, _active.CopyLabel, _active.ResultLayoutWidth,
            ActualWidth, ActualHeight, _widthMotion.Value, _widthMotion.Target, _heightMotion.Value, _heightMotion.Target,
            _widthAnimating, _active.ViewportWidth, _active.ViewportHeight, ContentLayers.ActualHeight,
            _sizeFromHeight, _clock.Elapsed.TotalMilliseconds - _sizeStartedMilliseconds,
            _active.ContentLayoutWidth, _active.ContentLayoutHeight,
            backing.Material == "composition-host-backdrop" && backing.Visible ? backing.AlignmentError : 0, contentAnchorError,
            _active.CanDismiss, _active.DismissFits(ContentLayers));
    }

    public IndicatorWindow()
    {
        InitializeComponent();
        _active = Capsule;
        _active.UseHostSurface();
        Wire(_active);
        InitializeInteraction();
        _hideTimer.Tick += (_, _) => CheckDismissal();
        _busyTimer.Tick += (_, _) => FlushBusy();
        SystemParameters.StaticPropertyChanged += AnimationPreferenceChanged;
        Closed += (_, _) =>
        {
            _visible = false;
            _fadingOut = false;
            _presentation.Hide();
            _contentGeneration++;
            SystemParameters.StaticPropertyChanged -= AnimationPreferenceChanged;
            CancelDismissal();
            CancelBusy();
            StopWidthMotion();
            foreach (var view in ContentLayers.Children.OfType<CapsuleView>())
            {
                view.StopAnimations();
                view.BeginAnimation(OpacityProperty, null);
            }
            _fades.Clear();
            _opacityRuns.Clear();
            BeginAnimation(OpacityProperty, null);
        };
        SourceInitialized += (_, _) =>
        {
            Win32.MakeOverlay(this, clickThrough: true);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WindowMessage);
        };
        ThemeService.AttachIndicator(this, inset: 18, cornerRadius: 22, opacitySource: BodyLayer);
        ContentLayers.LayoutUpdated += (_, _) => { AlignContentLayers(); SyncActionsWindow(); };
        SizeChanged += (_, _) => Reposition();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => { Fit(_active, animate: false); Reposition(); });
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        // Display removal and taskbar/work-area changes may happen while a busy state has no timer updates.
        if (message is 0x007E or 0x001A)
            Dispatcher.BeginInvoke(() =>
            {
                if (!_visible) return;
                RefreshMonitor();
                Fit(_active, animate: false);
                Reposition();
            });
        return 0;
    }

    private void Wire(CapsuleView view)
    {
        view.CopyRequested += () =>
        {
            if (view == _active && IsCurrentResult(_presentation.Generation)) CopyRequested?.Invoke();
        };
        view.DismissRequested += () =>
        {
            if (view == _active) DismissResult();
        };
    }

    internal void DismissResult()
    {
        if (_visible && _presentation.CanFadeOut) HideNow();
    }

    private System.Windows.Forms.Screen PreferredMonitor()
    {
        if (DiagnosticMonitor is { } diagnostic) return diagnostic;
        var foreground = Win32.GetForegroundWindow();
        System.Windows.Forms.Screen screen;
        if (foreground != 0)
            screen = System.Windows.Forms.Screen.FromHandle(foreground);
        else
        {
            Win32.GetCursorPos(out var p);
            screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(p.X, p.Y));
        }
        return screen;
    }

    private void RefreshMonitor(bool newRecording = false)
    {
        static IndicatorMonitor Describe(System.Windows.Forms.Screen screen)
        {
            var area = screen.WorkingArea;
            return new(screen.DeviceName, new(area.Left, area.Top, area.Width, area.Height));
        }
        _area = _anchor.Select(Describe(PreferredMonitor()), System.Windows.Forms.Screen.AllScreens.Select(Describe).ToArray(), newRecording);
    }

    private void Present(IndicatorVisualState state, Action<CapsuleView> apply, bool newRecording = false)
    {
        CancelDismissal();
        CancelBusy();
        _fadingOut = false;
        var transition = _presentation.Change(state, Animations);
        ResetInteraction();
        string? previousMonitor = _anchor.Current?.Name;
        if (!_visible || newRecording) RefreshMonitor(newRecording: true);
        if (_visible && previousMonitor != _anchor.Current?.Name)
        {
            // A fresh recording on another DPI must be positioned invisibly just like first show.
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            _visible = false;
            Hide();
            transition = transition with { Appearing = true, Crossfade = false };
        }

        // Busy-to-busy changes only the label; the same spinner keeps its phase.
        if (transition.PreserveSpinner)
        {
            _active.ShowBusyLabel(transition.Crossfade, apply);
            Fit(_active, animate: true);
            EnsureShown(transition);
            StartInteractionTracking();
            return;
        }

        var next = new CapsuleView { HorizontalAlignment = HorizontalAlignment.Center };
        next.UseHostSurface();
        Wire(next);
        apply(next);
        // Native layout can render reentrantly before the transition animations are attached.
        next.Opacity = transition.Crossfade ? 0 : 1;
        _active = next;
        foreach (var obsolete in ContentLayers.Children.OfType<CapsuleView>()
            .Where(c => !transition.Crossfade || c.Opacity < 0.01).ToArray())
        {
            obsolete.StopAnimations();
            ContentLayers.Children.Remove(obsolete);
            _fades.Remove(obsolete);
            _opacityRuns.Remove(obsolete);
        }
        ContentLayers.Children.Add(next);
        Fit(next, animate: !transition.Appearing);
        if (transition.Crossfade)
        {
            long generation = ++_contentGeneration;
            foreach (var outgoing in ContentLayers.Children.OfType<CapsuleView>().Where(c => c != next).ToArray())
            {
                _fades[outgoing] = generation;
                AnimateOpacity(outgoing, 0, transition.ContentMilliseconds, () =>
                {
                    outgoing.StopAnimations();
                    ContentLayers.Children.Remove(outgoing);
                    _fades.Remove(outgoing);
                    _opacityRuns.Remove(outgoing);
                }, apply =>
                {
                    if (!_fades.TryGetValue(outgoing, out long current) || current != generation) return false;
                    apply();
                    return true;
                });
            }
            AnimateOpacity(next, 1, transition.ContentMilliseconds);
        }
        else
        {
            foreach (var obsolete in ContentLayers.Children.OfType<CapsuleView>().Where(c => c != next).ToArray())
            {
                obsolete.StopAnimations();
                ContentLayers.Children.Remove(obsolete);
                _fades.Remove(obsolete);
                _opacityRuns.Remove(obsolete);
            }
        }
        EnsureShown(transition);
        StartInteractionTracking();
    }

    private void EnsureShown(IndicatorTransition transition)
    {
        double opacity = Opacity;
        BeginAnimation(OpacityProperty, null);
        if (!_visible)
        {
            _visible = true;
            Opacity = 0;
            // Creating the HWND at the chosen monitor establishes its DPI before measuring content.
            new WindowInteropHelper(this).EnsureHandle();
            Win32.MoveTo(this, _area.Left, _area.Top);
            Fit(_active, animate: false);
            Show();
            UpdateLayout();
            Fit(_active, animate: false);
            Reposition();
            long generation = transition.Generation;
            Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                if (!_visible || !_presentation.IsCurrent(generation)) return;
                Reposition();
                AnimateOpacity(this, 1, transition.AppearanceMilliseconds,
                    applyCompletion: apply => _presentation.ApplyIfCurrent(generation, apply));
            });
        }
        else
        {
            Opacity = opacity;
            AnimateOpacity(this, 1, transition.AppearanceMilliseconds,
                applyCompletion: apply => _presentation.ApplyIfCurrent(transition.Generation, apply));
        }
    }

    private void Fit(CapsuleView view, bool animate)
    {
        if (_area.Width <= 0) return;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        view.ConstrainWidth(Math.Max(1, _area.Width / dpi - 36));
        _naturalWidth = view.NaturalWidth();
        _naturalHeight = view.NaturalHeight();
        double desired = Math.Min(_area.Width / dpi, _naturalWidth + 36);
        double desiredHeight = _naturalHeight + 36;
        if (!animate || !Animations)
        {
            StopWidthMotion();
            _sizeFromHeight = desiredHeight;
            _sizeStartedMilliseconds = _clock.Elapsed.TotalMilliseconds;
            _widthMotion.Snap(desired);
            _heightMotion.Snap(desiredHeight);
            ApplyDimensions(desired, desiredHeight);
            return;
        }
        // An unchanged label must not restart the shared size transition.
        ApplyDimensions(Width, Height);
        if (_widthAnimating && Math.Abs(_widthMotion.Target - desired) < 0.1
            && Math.Abs(_heightMotion.Target - desiredHeight) < 0.1) return;
        if (!_widthAnimating)
        {
            _widthMotion.Snap(ActualWidth > 0 ? ActualWidth : Width);
            _heightMotion.Snap(ActualHeight > 0 ? ActualHeight : Height);
        }
        _sizeFromHeight = _heightMotion.Value;
        _sizeStartedMilliseconds = _clock.Elapsed.TotalMilliseconds;
        _widthMotion.MoveTo(desired);
        _heightMotion.MoveTo(desiredHeight);
        if (_widthMotion.IsSettled && _heightMotion.IsSettled)
        {
            ApplyDimensions(desired, desiredHeight);
            return;
        }
        _lastWidthFrame = _clock.Elapsed;
        if (_widthAnimating) return;
        _widthAnimating = true;
        CompositionTarget.Rendering += AdvanceWidth;
    }

    private void AdvanceWidth(object? sender, EventArgs args)
    {
        if (_advancingSize) return;
        _advancingSize = true;
        try
        {
            var time = _clock.Elapsed;
            var previous = _lastWidthFrame;
            // Resizing can reenter Rendering through WPF's native/layout synchronization.
            // Consume this interval before applying bounds so it can never be counted twice.
            _lastWidthFrame = time;
            if (previous is { } last)
            {
                var elapsed = time - last;
                double width = Math.Max(37, _widthMotion.Advance(elapsed));
                double height = Math.Max(IndicatorCardLayout.CompactHeight + 36, _heightMotion.Advance(elapsed));
                ApplyDimensions(width, height);
                if (_widthMotion.IsSettled && _heightMotion.IsSettled) StopWidthMotion();
            }
        }
        finally { _advancingSize = false; }
    }

    private void StopWidthMotion()
    {
        if (_widthAnimating) CompositionTarget.Rendering -= AdvanceWidth;
        _widthAnimating = false;
        _lastWidthFrame = null;
    }

    private void ApplyDimensions(double width, double height)
    {
        double radius = IndicatorCardLayout.CornerRadius(Math.Max(44, height - 36));
        try
        {
            bool native = new WindowInteropHelper(this).Handle != 0;
            if (native)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                int pixelWidth = Math.Max(1, (int)Math.Round(width * dpi.DpiScaleX));
                int pixelHeight = Math.Max(1, (int)Math.Round(height * dpi.DpiScaleY));
                var point = IndicatorLayout.Place(_area, pixelWidth, pixelHeight, Position);
                // Native resizing can reenter Rendering. Prepare both content and material before it.
                radius = ApplySurfaceDimensions(pixelWidth / dpi.DpiScaleX, pixelHeight / dpi.DpiScaleY);
                ThemeService.BeginIndicatorGeometryUpdate(this,
                    new System.Drawing.Rectangle(point.X, point.Y, pixelWidth, pixelHeight), radius);
                bool positioning = _positioning;
                _positioning = true;
                try { Win32.SetBounds(this, point.X, point.Y, pixelWidth, pixelHeight); }
                finally { _positioning = positioning; }
            }
            else
            {
                radius = ApplySurfaceDimensions(width, height);
                Width = width;
                Height = height;
                Reposition();
            }
        }
        finally { ThemeService.UpdateIndicatorGeometry(this, inset: 18, cornerRadius: radius); }
    }

    private double ApplySurfaceDimensions(double width, double height)
    {
        double bodyWidth = Math.Max(1, width - 36), bodyHeight = Math.Max(44, height - 36);
        foreach (var layer in ContentLayers.Children.OfType<CapsuleView>())
            layer.SetViewport(bodyWidth, bodyHeight, Position == IndicatorPosition.BottomCenter);
        double radius = IndicatorCardLayout.CornerRadius(bodyHeight);
        SurfaceShadow.CornerRadius = SurfaceOutline.CornerRadius = new CornerRadius(radius);
        SurfaceSheen.CornerRadius = new CornerRadius(radius - 1);
        SurfaceInnerEdge.CornerRadius = new CornerRadius(radius - 2);
        return radius;
    }

    private void AlignContentLayers()
    {
        if (!_visible || _area.Width <= 0) return;
        var bounds = Win32.PixelBounds(this);
        var dpi = VisualTreeHelper.GetDpi(this);
        foreach (var layer in ContentLayers.Children.OfType<CapsuleView>())
        {
            if (!layer.IsArrangeValid) continue;
            var target = IndicatorLayout.Place(_area, (int)Math.Round((layer.NaturalWidth() + 36) * dpi.DpiScaleX),
                (int)Math.Round((layer.NaturalHeight() + 36) * dpi.DpiScaleY), Position);
            // Correct nested WPF rounding once in render coordinates, keeping glyphs on the same physical pixels.
            layer.AlignContent(this, new Point((target.X + Math.Round(19 * dpi.DpiScaleX) - bounds.Left) / dpi.DpiScaleX,
                (target.Y + Math.Round(19 * dpi.DpiScaleY) - bounds.Top) / dpi.DpiScaleY));
        }
    }

    private void Reposition()
    {
        if (!_visible || _positioning || _area.Width <= 0) return;
        _positioning = true;
        try
        {
            RefreshMonitor();
            var (w, h) = Win32.PixelSize(this);
            var point = IndicatorLayout.Place(_area, w, h, Position);
            Win32.MoveTo(this, point.X, point.Y);
        }
        finally { _positioning = false; }
    }

    private void AnimateOpacity(UIElement element, double target, int milliseconds, Action? completed = null,
        Func<Action, bool>? applyCompletion = null)
    {
        double start = element.Opacity;
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = start;
        long run = ++_opacityGeneration;
        _opacityRuns[element] = run;
        void Complete()
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = target;
            _opacityRuns.Remove(element);
            completed?.Invoke();
        }
        void CompleteIfCurrent()
        {
            if (!_opacityRuns.TryGetValue(element, out long current) || current != run) return;
            if (applyCompletion is null) Complete();
            else applyCompletion(Complete);
        }
        if (milliseconds == 0)
        {
            CompleteIfCurrent();
            return;
        }
        var fade = new DoubleAnimation(start, target, TimeSpan.FromMilliseconds(milliseconds))
        { EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } };
        fade.Completed += (_, _) => CompleteIfCurrent();
        element.BeginAnimation(OpacityProperty, fade);
    }

    public void ShowRecording(string note, bool edit = false)
    {
        Present(IndicatorVisualState.Recording, c => c.ShowRecording(note, edit), newRecording: true);
    }

    public void SetRecordingMode(string note, bool edit)
    {
        if (_presentation.State != IndicatorVisualState.Recording) return;
        _active.ShowBusyLabel(Animations, c => c.UpdateRecordingMode(note, edit));
        Fit(_active, animate: true);
    }

    public void SetRecordingNote(string note, bool warn)
    {
        if (_presentation.State != IndicatorVisualState.Recording) return;
        _active.ShowBusyLabel(Animations, c => c.SetNote(note, warn));
        Fit(_active, animate: true);
    }
    public void SetElapsed(TimeSpan elapsed) => _active.SetElapsed(elapsed);
    public void PushLevel(float rms) => _active.PushLevel(rms);

    public void ShowBusy(string text)
    {
        CancelDismissal();
        if (!Animations || !_visible || _fadingOut || _presentation.State != IndicatorVisualState.Recording)
        {
            Present(IndicatorVisualState.Busy, c => c.ShowBusy(text));
            return;
        }
        _busyDelay.Queue(text, _clock.Elapsed);
        ScheduleBusy();
    }

    private void ScheduleBusy()
    {
        _busyTimer.Stop();
        _busyTimer.Interval = _busyDelay.Remaining(_clock.Elapsed);
        _busyTimer.Start();
    }

    private void FlushBusy()
    {
        _busyTimer.Stop();
        if (_busyDelay.TryTake(_clock.Elapsed, out string text))
            Present(IndicatorVisualState.Busy, c => c.ShowBusy(text));
        else if (_busyDelay.IsPending)
            ScheduleBusy();
    }

    private void CancelBusy()
    {
        _busyTimer.Stop();
        _busyDelay.Cancel();
    }

    public void ShowResult(string text, string note, bool canCopy)
    {
        Present(IndicatorVisualState.Result, c => c.ShowResult(text, note, canCopy));
        BeginDismissal();
    }

    public void ShowCopied(string text, string why = "")
    {
        Present(IndicatorVisualState.Copied, c => c.ShowCopied(text, why));
        BeginDismissal();
    }

    public void ShowPasted(string text, string note)
    {
        Present(IndicatorVisualState.Result, c => c.ShowPasted(text, note));
        BeginDismissal();
    }

    public void ConfirmCopied()
    {
        if (IsCurrentResult(_presentation.Generation)) HideNow();
    }

    public void ShowMessage(string text, bool error)
    {
        Present(IndicatorVisualState.Message, c => c.ShowMessage(text, error));
        BeginDismissal();
    }

    public void HideNow()
    {
        _visible = false;
        StopInteractionTracking();
        CancelDismissal();
        CancelBusy();
        StopWidthMotion();
        _fadingOut = false;
        _presentation.Hide();
        _contentGeneration++;
        _fades.Clear();
        _opacityRuns.Clear();
        foreach (var view in ContentLayers.Children.OfType<CapsuleView>().ToArray())
        {
            view.StopAnimations();
            view.BeginAnimation(OpacityProperty, null);
            if (view != _active) ContentLayers.Children.Remove(view);
        }
        _active.Opacity = 1;
        ResetInteraction();
        BeginAnimation(OpacityProperty, null);
        Hide();
    }

    private void BeginDismissal()
    {
        if (!DiagnosticDismissal) return;
        _dismissal.Begin(_clock.Elapsed, _presentation.Generation);
        CheckDismissal();
    }

    private void CancelDismissal()
    {
        _hideTimer.Stop();
        _dismissal.Cancel();
    }

    private void CheckDismissal()
    {
        _hideTimer.Stop();
        if (!_visible || !_presentation.CanFadeOut)
        {
            _dismissal.Cancel();
            return;
        }
        var step = _dismissal.Check(_clock.Elapsed, _presentation.Generation,
            Animations ? IndicatorPresentation.FadeOutMilliseconds : 0);
        if (step.Phase == IndicatorDismissalPhase.Hide)
        {
            HideNow();
            return;
        }
        if (step.Phase == IndicatorDismissalPhase.None) return;
        if (step.Phase == IndicatorDismissalPhase.Fading && !_fadingOut)
            FadeOut((int)Math.Ceiling(step.Remaining.TotalMilliseconds));
        // Keep a deadline tick even while animating, so a delayed animation completion cannot prolong the card.
        _hideTimer.Interval = step.Remaining > TimeSpan.Zero ? step.Remaining : TimeSpan.FromMilliseconds(1);
        _hideTimer.Start();
    }

    internal void FadeOut() => FadeOut(Animations ? IndicatorPresentation.FadeOutMilliseconds : 0);

    private void FadeOut(int milliseconds)
    {
        if (!_presentation.CanFadeOut) return;
        _fadingOut = true;
        long generation = _presentation.Generation;
        AnimateOpacity(this, 0, milliseconds, HideNow,
            apply => _presentation.ApplyIfCurrent(generation, apply));
    }

    private void AnimationPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(SystemParameters.ClientAreaAnimation) || Animations) return;
        if (_fadingOut)
        {
            HideNow();
            return;
        }
        if (_busyDelay.IsPending)
        {
            _busyDelay.TryTake(TimeSpan.MaxValue, out string text);
            Present(IndicatorVisualState.Busy, c => c.ShowBusy(text));
        }
        StopWidthMotion();
        if (_visible) Fit(_active, animate: false);
        foreach (var obsolete in ContentLayers.Children.OfType<CapsuleView>().Where(c => c != _active).ToArray())
        {
            obsolete.StopAnimations();
            obsolete.BeginAnimation(OpacityProperty, null);
            ContentLayers.Children.Remove(obsolete);
        }
        _fades.Clear();
        _opacityRuns.Clear();
        _active.BeginAnimation(OpacityProperty, null);
        _active.Opacity = 1;
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        SnapInteractionAnimations();
    }
}

internal sealed record IndicatorFrame(string State, int X, int Y, int Width, int Height, int ExpectedX, int ExpectedY,
    double Opacity, double DpiScale, string Elapsed, double WaveTotalHeight, int SpinnerStarts, int Layers, double NaturalWidth, double WidthDip,
    double ContentOpacity, bool PendingBusy, bool CopyFits, double NaturalHeight, double HeightDip,
    int ResultLength, double ResultHeight, string CopyLabel, double ResultLayoutWidth,
    double ActualWidthDip, double ActualHeightDip, double MotionWidth, double TargetWidth, double MotionHeight, double TargetHeight,
    bool SizeAnimating, double ViewportWidth, double ViewportHeight, double ClipHeight,
    double SizeFromHeight, double SizeElapsedMilliseconds, double ContentLayoutWidth, double ContentLayoutHeight,
    int BackingAlignmentError, double ContentAnchorError, bool CanDismiss, bool DismissFits);
