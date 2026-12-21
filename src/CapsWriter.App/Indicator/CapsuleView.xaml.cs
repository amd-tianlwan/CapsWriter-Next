using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using CapsWriter.Core.Output;

namespace CapsWriter.App.Indicator;

/// <summary>
/// The voice-input capsule: a pulsing dot, live waveform and timer while recording, a spinner while recognizing
/// and polishing, then the result (with a copy button) or a message. Shown by the indicator window and, as a
/// preview, on the 语音输入 settings page.
/// </summary>
public partial class CapsuleView : UserControl
{
    private const int Bars = 24;
    private const double BarWidth = 2.5, BarGap = 1.5, MinBar = 3, MaxBar = 26;

    private static readonly SolidColorBrush DictationDot = Frozen(Color.FromRgb(0xFF, 0x4D, 0x4F)), DictationHalo = Frozen(Color.FromArgb(0x55, 0xFF, 0x4D, 0x4F));
    private static readonly SolidColorBrush EditDot = Frozen(Color.FromRgb(0x6C, 0x9C, 0xFF)), EditHalo = Frozen(Color.FromArgb(0x55, 0x6C, 0x9C, 0xFF));

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private readonly Rectangle[] _bars = new Rectangle[Bars];
    private readonly IndicatorWaveform _waveform = new(Bars);
    private Storyboard? _pulse, _spin;
    private UIElement? _icon;
    private bool _animationsRunning, _renderingWave;
    private TimeSpan? _lastFrame;
    private long _labelGeneration;
    private bool _expanded, _recording;
    private double _availableWidth = double.PositiveInfinity;
    private bool _anchorBottom = true;
    private Button CopyButton => Actions.CopyElement;
    private Button DismissButton => Actions.DismissElement;
    private TextBlock CopyText => Actions.CopyLabelElement;
    internal int SpinnerStarts { get; private set; }
    internal string ElapsedText => Timer.Text;
    internal double WaveTotalHeight => System.Linq.Enumerable.Sum(_bars, b => b.Height * ((ScaleTransform)b.RenderTransform).ScaleY);
    internal string ResultText => Result.Text;
    internal string CopyLabel => CopyText.Text;
    internal double ResultHeight => Result.ActualHeight;
    internal double ResultLayoutWidth => Result.ActualWidth;
    internal double ContentLayoutWidth => LayoutRoot.ActualWidth;
    internal double ContentLayoutHeight => LayoutRoot.ActualHeight;
    internal Point ContentOrigin(Visual ancestor) => ContentLayout.TransformToAncestor(ancestor).Transform(new Point());
    internal void AlignContent(Visual ancestor, Point origin)
    {
        var current = ContentOrigin(ancestor);
        if (Math.Abs(origin.X - current.X) < 0.001 && Math.Abs(origin.Y - current.Y) < 0.001) return;
        if (ContentLayout.RenderTransform is not TranslateTransform offset)
            ContentLayout.RenderTransform = offset = new TranslateTransform();
        offset.X += origin.X - current.X;
        offset.Y += origin.Y - current.Y;
    }
    internal double ViewportWidth => Pill.Width;
    internal double ViewportHeight => Pill.Height;

    internal bool CopyFits(FrameworkElement viewport)
    {
        if (!CanCopy) return true;
        if (!viewport.IsAncestorOf(CopyButton) || !CopyButton.IsArrangeValid || CopyButton.ActualWidth <= 0
            || CopyButton.ActualHeight <= 0 || viewport.ActualWidth <= 0 || viewport.ActualHeight <= 0) return false;
        var bounds = CopyButton.TransformToAncestor(viewport).TransformBounds(new Rect(CopyButton.RenderSize));
        return bounds.Left >= -0.5 && bounds.Right <= viewport.ActualWidth + 0.5 && bounds.Top >= -0.5
            && bounds.Bottom <= viewport.ActualHeight + 0.5
            && CopyText.ActualWidth + 0.5 >= CopyText.DesiredSize.Width;
    }

    internal bool DismissFits(FrameworkElement viewport)
    {
        if (!CanDismiss) return true;
        if (!viewport.IsAncestorOf(DismissButton) || !DismissButton.IsArrangeValid || DismissButton.ActualWidth <= 0
            || DismissButton.ActualHeight <= 0 || viewport.ActualWidth <= 0 || viewport.ActualHeight <= 0) return false;
        var bounds = DismissButton.TransformToAncestor(viewport).TransformBounds(new Rect(DismissButton.RenderSize));
        return bounds.Left >= -0.5 && bounds.Right <= viewport.ActualWidth + 0.5 && bounds.Top >= -0.5
            && bounds.Bottom <= viewport.ActualHeight + 0.5;
    }

    /// <summary>The 复制 button was clicked.</summary>
    public event Action? CopyRequested;
    public event Action? DismissRequested;

    public CapsuleView()
    {
        InitializeComponent();
        Actions.CopyRequested += () => CopyRequested?.Invoke();
        Actions.DismissRequested += () => DismissRequested?.Invoke();
        for (int i = 0; i < Bars; i++)
        {
            var bar = new Rectangle
            {
                Width = BarWidth, Height = MaxBar, RadiusX = 1.5, RadiusY = 1.5, Opacity = 0.9,
                RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, MinBar / MaxBar),
            };
            bar.SetResourceReference(Shape.FillProperty, "GlassOverlayTextBrush");
            Canvas.SetLeft(bar, i * (BarWidth + BarGap));
            Canvas.SetTop(bar, (Wave.Height - MaxBar) / 2);
            Wave.Children.Add(bar);
            _bars[i] = bar;
        }
        Loaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged += AnimationPreferenceChanged;
            UpdateWaveRendering();
        };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= AnimationPreferenceChanged;
            StopAnimations();
        };
    }

    private void AnimationPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(SystemParameters.ClientAreaAnimation)) return;
        if (!SystemParameters.ClientAreaAnimation)
        {
            StopAnimations();
            _waveform.Snap();
            RenderWave();
        }
        else
        {
            SetIcon(_icon);
            UpdateWaveRendering();
        }
    }

    /// <summary>Whether the copy button is showing.</summary>
    public bool CanCopy => Actions.CopyVisible;
    public bool CanDismiss => Actions.DismissVisible;

    internal Rect ActionBounds(Visual ancestor) => Actions.IsArrangeValid
        ? Actions.TransformToAncestor(ancestor).TransformBounds(new Rect(Actions.RenderSize)) : Rect.Empty;
    internal Rect CopyBounds(Visual ancestor) => Actions.CopyBounds(ancestor);
    internal Rect DismissBounds(Visual ancestor) => Actions.DismissBounds(ancestor);

    /// <summary>The floating host owns one continuous material even while its content changes.</summary>
    internal void UseHostSurface()
    {
        Pill.Background = Brushes.Transparent;
        Pill.BorderBrush = Brushes.Transparent;
        Sheen.Visibility = Visibility.Collapsed;
        Actions.UsePlaceholder();
    }

    private void SetIcon(UIElement? icon)
    {
        if (_icon == icon && _animationsRunning)
            return;
        _icon = icon;
        foreach (UIElement e in new UIElement[] { Dot, Halo, Spinner, Check, Cross, Clipboard })
            e.Visibility = Visibility.Collapsed;
        _pulse?.Stop();
        _spin?.Stop();
        if (icon == Dot)
        {
            Dot.Visibility = Halo.Visibility = Visibility.Visible;
            if (SystemParameters.ClientAreaAnimation)
            {
                _pulse ??= Pulse();
                _pulse.Begin();
            }
        }
        else if (icon == Spinner)
        {
            Spinner.Visibility = Visibility.Visible;
            if (SystemParameters.ClientAreaAnimation)
            {
                _spin ??= Spin();
                _spin.Begin();
                SpinnerStarts++;
            }
        }
        else if (icon is not null)
        {
            icon.Visibility = Visibility.Visible;
        }
        _animationsRunning = true;
    }

    private Storyboard Pulse()
    {
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        foreach (var prop in new[] { "ScaleX", "ScaleY" })
        {
            var a = new DoubleAnimation(0.6, 1.25, TimeSpan.FromMilliseconds(900)) { AutoReverse = true, EasingFunction = new SineEase() };
            Storyboard.SetTarget(a, Halo);
            Storyboard.SetTargetProperty(a, new PropertyPath($"RenderTransform.{prop}"));
            sb.Children.Add(a);
        }
        return sb;
    }

    private Storyboard Spin()
    {
        var sb = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
        var a = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900));
        Storyboard.SetTarget(a, Spinner);
        Storyboard.SetTargetProperty(a, new PropertyPath("RenderTransform.Angle"));
        sb.Children.Add(a);
        return sb;
    }

    private void Reset(bool wave, bool timer)
    {
        _recording = wave;
        Wave.Visibility = wave ? Visibility.Visible : Visibility.Collapsed;
        UpdateWaveRendering();
        Timer.Visibility = timer ? Visibility.Visible : Visibility.Collapsed;
        Actions.CopyVisible = false;
        Actions.DismissVisible = false;
        CopyText.Text = "复制";
        Status.SetResourceReference(ForegroundProperty, "GlassOverlayTextBrush");
        Status.Margin = new Thickness(0, 0, 0, 1);
        Status.FontSize = StatusGhost.FontSize = 14;
    }

    private void SetLayout(bool expanded)
    {
        _expanded = expanded;
        LayoutRoot.Margin = expanded ? new Thickness(16, 12, 16, 14) : new Thickness(14, 0, 14, 0);
        HeaderRow.Height = expanded ? new GridLength(28) : new GridLength(1, GridUnitType.Star);
        ResultRow.Height = expanded ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ResultViewport.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (expanded) Status.FontSize = StatusGhost.FontSize = 12;
        var size = IndicatorCardLayout.Size(expanded, _availableWidth);
        UpdateResultWidth();
        SetViewport(size.Width, size.Height);
    }

    internal void SetViewport(double width, double height, bool anchorBottom = true)
    {
        _anchorBottom = anchorBottom;
        Pill.Width = Math.Max(1, width);
        Pill.Height = Math.Max(IndicatorCardLayout.CompactHeight, height);
        // Content keeps its final screen position while only the surface and clip grow.
        Canvas.SetLeft(ContentLayout, (Pill.Width - NaturalWidth()) / 2);
        Canvas.SetTop(ContentLayout, anchorBottom ? Pill.Height - NaturalHeight() : 0);
        double radius = IndicatorCardLayout.CornerRadius(height);
        Pill.CornerRadius = new CornerRadius(radius);
        Sheen.CornerRadius = new CornerRadius(radius - 1);
    }

    /// <param name="edit">An instruction for the selected text: the dot is blue instead of red.</param>
    public void ShowRecording(string note, bool edit = false)
    {
        _waveform.Reset();
        RenderWave();
        Dot.Fill = edit ? EditDot : DictationDot;
        Halo.Fill = edit ? EditHalo : DictationHalo;
        SetIcon(Dot);
        Reset(wave: true, timer: true);
        SetLayout(expanded: false);
        SetNote(note, warn: false);
        Timer.Text = "0:00";
    }

    /// <summary>Selection detection must not restart the recording timer, waveform or pulse.</summary>
    public void UpdateRecordingMode(string note, bool edit)
    {
        Dot.Fill = edit ? EditDot : DictationDot;
        Halo.Fill = edit ? EditHalo : DictationHalo;
        SetNote(note, warn: false);
    }

    public void ConstrainWidth(double available)
    {
        _availableWidth = available;
        UpdateResultWidth();
    }

    private void UpdateResultWidth()
    {
        ContentLayout.Width = Math.Max(1, NaturalWidth() - 2);
        ContentLayout.Height = Math.Max(1, NaturalHeight() - 2);
        // Keep line breaks stable while the viewport reveals the final layout during expansion.
        Result.Width = Math.Max(1, NaturalWidth() - LayoutRoot.Margin.Left - LayoutRoot.Margin.Right
            - Pill.BorderThickness.Left - Pill.BorderThickness.Right);
        SetViewport(Pill.Width, Pill.Height, _anchorBottom);
    }

    public double NaturalWidth() => IndicatorCardLayout.Size(_expanded, _availableWidth).Width;
    public double NaturalHeight() => IndicatorCardLayout.Size(_expanded, _availableWidth).Height;

    public void ShowBusyLabel(bool animate, Action<CapsuleView> apply)
    {
        string previous = Status.Text;
        var foreground = Status.Foreground;
        double previousWidth = Status.ActualWidth;
        var previousMargin = Status.Margin;
        apply(this);
        if (previous == Status.Text)
            return;
        long generation = ++_labelGeneration;
        Status.BeginAnimation(OpacityProperty, null);
        StatusGhost.BeginAnimation(OpacityProperty, null);
        Status.Opacity = 1;
        StatusGhost.Opacity = 0;
        StatusGhost.Text = "";
        if (!animate)
            return;
        StatusGhost.Text = previous;
        StatusGhost.Foreground = foreground;
        StatusGhost.Width = previousWidth;
        StatusGhost.Margin = previousMargin;
        Status.Opacity = 0;
        var duration = TimeSpan.FromMilliseconds(Core.Output.IndicatorPresentation.ContentMilliseconds);
        var fade = new DoubleAnimation(1, duration);
        fade.Completed += (_, _) =>
        {
            if (generation != _labelGeneration) return;
            Status.BeginAnimation(OpacityProperty, null);
            Status.Opacity = 1;
            StatusGhost.BeginAnimation(OpacityProperty, null);
            StatusGhost.Opacity = 0;
            StatusGhost.Text = "";
        };
        Status.BeginAnimation(OpacityProperty, fade);
        StatusGhost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, duration));
    }

    /// <summary>The note next to the waveform while recording ("修改选中的 42 字", "没有选中文字").</summary>
    public void SetNote(string note, bool warn)
    {
        Status.Text = note;
        Status.SetResourceReference(ForegroundProperty, warn ? "GlassOverlayWarningBrush" : "GlassOverlayTextBrush");
        if (_recording)
        {
            Wave.Visibility = note.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateWaveRendering();
        }
    }

    public void SetElapsed(TimeSpan elapsed) => Timer.Text = $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";

    public void PushLevel(float rms)
    {
        double db = 20 * Math.Log10(Math.Max(rms, 1e-6));
        PushLevelValue(Math.Clamp((db + 55) / 40, 0, 1));
    }

    private void PushLevelValue(double v)
    {
        _waveform.Push(v);
        if (!IsLoaded || !SystemParameters.ClientAreaAnimation)
        {
            _waveform.Snap();
            RenderWave();
        }
    }

    private void UpdateWaveRendering()
    {
        bool render = IsLoaded && Wave.Visibility == Visibility.Visible && SystemParameters.ClientAreaAnimation;
        if (_renderingWave == render) return;
        _renderingWave = render;
        _lastFrame = null;
        if (render) CompositionTarget.Rendering += AdvanceWave;
        else CompositionTarget.Rendering -= AdvanceWave;
    }

    private void AdvanceWave(object? sender, EventArgs args)
    {
        var time = ((RenderingEventArgs)args).RenderingTime;
        if (_lastFrame is { } previous)
        {
            _waveform.Advance(time - previous);
            RenderWave();
        }
        _lastFrame = time;
    }

    private void RenderWave()
    {
        for (int i = 0; i < Bars; i++)
            ((ScaleTransform)_bars[i].RenderTransform).ScaleY = (MinBar + _waveform[i] * (MaxBar - MinBar)) / MaxBar;
    }

    public void ShowBusy(string text)
    {
        SetIcon(Spinner);
        Reset(wave: false, timer: false);
        SetLayout(expanded: false);
        Status.Text = text;
    }

    /// <summary>The finished result; <paramref name="note"/> explains a fallback or retry.</summary>
    public void ShowResult(string text, string note, bool canCopy)
    {
        SetIcon(Check);
        Reset(wave: false, timer: false);
        SetLayout(expanded: true);
        Status.Text = note.Length > 0 ? $"已输入 · {note}" : "已输入";
        Result.Text = text.Length > 0 ? text.ReplaceLineEndings(" ") : "（没有识别到内容）";
        Actions.CopyVisible = canCopy && text.Length > 0;
        Actions.DismissVisible = true;
    }

    /// <summary>Pasted where nothing showed a text field; <paramref name="note"/> says how to get it if it did not arrive.</summary>
    public void ShowPasted(string text, string note)
    {
        SetIcon(Clipboard);
        Reset(wave: false, timer: false);
        SetLayout(expanded: true);
        Status.Text = note.Length > 0 ? $"已粘贴 · {note}" : "已粘贴";
        Result.Text = text.ReplaceLineEndings(" ");
        Actions.CopyVisible = text.Length > 0;
        Actions.DismissVisible = true;
    }

    /// <summary>Nothing could take the text, so it went to the clipboard; <paramref name="why"/> when it says why ("窗口切换了").</summary>
    public void ShowCopied(string text, string why = "")
    {
        SetIcon(Clipboard);
        Reset(wave: false, timer: false);
        SetLayout(expanded: true);
        Status.Text = why.Length > 0 ? $"{why}，已复制" : "已复制，按 Ctrl+V 粘贴";
        Result.Text = text.ReplaceLineEndings(" ");
        Actions.CopyVisible = text.Length > 0;
        Actions.DismissVisible = true;
    }

    public void ShowMessage(string text, bool error)
    {
        SetIcon(error ? Cross : null);
        Reset(wave: false, timer: false);
        SetLayout(expanded: true);
        Status.Text = error ? "处理失败" : "提示";
        Result.Text = text.ReplaceLineEndings(" ");
        Status.SetResourceReference(ForegroundProperty, error ? "GlassOverlayWarningBrush" : "GlassOverlayTextBrush");
        Actions.DismissVisible = true;
    }

    /// <summary>After the copy button was used: the button confirms instead of offering again.</summary>
    public void MarkCopied() => CopyText.Text = "已复制";

    public void StopAnimations()
    {
        _pulse?.Stop();
        _spin?.Stop();
        _animationsRunning = false;
        if (_renderingWave) CompositionTarget.Rendering -= AdvanceWave;
        _renderingWave = false;
        _lastFrame = null;
        _labelGeneration++;
        Status.BeginAnimation(OpacityProperty, null);
        StatusGhost.BeginAnimation(OpacityProperty, null);
        Status.Opacity = 1;
        StatusGhost.Opacity = 0;
        StatusGhost.Text = "";
    }

    /// <summary>A fixed look of each state for the settings preview (no animation).</summary>
    public void ShowSample(CapsuleSample sample)
    {
        const string text = "我们明天下午三点开个会吧。";
        switch (sample)
        {
            case CapsuleSample.Recording:
                ShowRecording("");
                foreach (var v in new[] { 0.1, 0.25, 0.45, 0.7, 0.5, 0.3, 0.4, 0.65, 0.9, 0.6, 0.35, 0.2, 0.3, 0.5, 0.75, 0.45, 0.25, 0.15, 0.3, 0.55, 0.8, 0.5, 0.3, 0.2 })
                    PushLevelValue(v);
                Timer.Text = "0:07";
                break;
            case CapsuleSample.Done:
                ShowResult(text, "", canCopy: true);
                break;
            case CapsuleSample.Copied:
                ShowCopied(text);
                break;
            case CapsuleSample.Unconfirmed:
                ShowPasted(text, Platform.Dictation.DictationPipeline.UnconfirmedNote);
                break;
            case CapsuleSample.Edit:
                ShowResult("VLM → vLLM ×2，王天乐 → Tianle Wang", "已修改", canCopy: true);
                break;
        }
        StopAnimations();
        _waveform.Snap();
        RenderWave();
        Halo.RenderTransform = new ScaleTransform(1, 1);
    }

}

public enum CapsuleSample
{
    Recording,
    Done,
    Copied,
    Edit,
    Unconfirmed,
}
