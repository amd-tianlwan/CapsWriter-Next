using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace CapsWriter.App.Indicator;

public partial class CapsuleActionsView : UserControl
{
    private bool _copyVisible, _dismissVisible, _placeholder;

    public CapsuleActionsView() => InitializeComponent();

    internal Button CopyElement => CopyButton;
    internal Button DismissElement => DismissButton;
    internal TextBlock CopyLabelElement => CopyText;

    internal bool CopyVisible
    {
        get => _copyVisible;
        set { _copyVisible = value; UpdateVisibility(); }
    }

    internal bool DismissVisible
    {
        get => _dismissVisible;
        set { _dismissVisible = value; UpdateVisibility(); }
    }

    internal string CopyLabel { get => CopyText.Text; set => CopyText.Text = value; }

    internal event Action? CopyRequested;
    internal event Action? DismissRequested;

    internal void UsePlaceholder()
    {
        // Hidden reserves the same layout while the detached window is the only automation/input surface.
        _placeholder = true;
        Opacity = 0;
        IsHitTestVisible = false;
        UpdateVisibility();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new ActionsAutomationPeer(this);

    private sealed class ActionsAutomationPeer(CapsuleActionsView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(CapsuleActionsView);
        protected override bool IsControlElementCore() => !owner._placeholder;
        protected override bool IsContentElementCore() => !owner._placeholder;
        protected override List<AutomationPeer>? GetChildrenCore() => owner._placeholder ? null : base.GetChildrenCore();
    }

    internal void UseDetachedSurface()
    {
        CopyButton.SetResourceReference(BackgroundProperty, "GlassOverlayFallbackBrush");
        DismissButton.SetResourceReference(BackgroundProperty, "GlassOverlayFallbackBrush");
    }

    private void UpdateVisibility()
    {
        var visible = _placeholder ? Visibility.Hidden : Visibility.Visible;
        CopyButton.Visibility = _copyVisible ? visible : Visibility.Collapsed;
        DismissButton.Visibility = _dismissVisible ? visible : Visibility.Collapsed;
    }

    internal Rect CopyBounds(Visual ancestor) => Bounds(CopyButton, ancestor, _copyVisible);
    internal Rect DismissBounds(Visual ancestor) => Bounds(DismissButton, ancestor, _dismissVisible);

    private static Rect Bounds(FrameworkElement element, Visual ancestor, bool visible)
    {
        if (!visible || !element.IsArrangeValid || element.ActualWidth <= 0 || element.ActualHeight <= 0)
            return Rect.Empty;
        return element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
    }

    internal void InvokeCopy() { if (_copyVisible && !_placeholder) CopyRequested?.Invoke(); }
    internal void InvokeDismiss() { if (_dismissVisible && !_placeholder) DismissRequested?.Invoke(); }
    private void OnCopy(object sender, RoutedEventArgs e) => InvokeCopy();
    private void OnDismiss(object sender, RoutedEventArgs e) => InvokeDismiss();
}
