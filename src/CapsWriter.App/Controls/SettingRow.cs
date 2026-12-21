using System.Windows;
using System.Windows.Controls;

namespace CapsWriter.App.Controls;

/// <summary>
/// A settings row that puts the editor below its label when the available width is limited.
/// </summary>
public class SettingRow : ContentControl
{
    private static readonly DependencyPropertyKey IsCompactPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(IsCompact), typeof(bool), typeof(SettingRow), new PropertyMetadata(true));

    public static readonly DependencyProperty IsCompactProperty = IsCompactPropertyKey.DependencyProperty;

    public bool IsCompact => (bool)GetValue(IsCompactProperty);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        SetValue(IsCompactPropertyKey, sizeInfo.NewSize.Width < 620);
    }

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(SettingRow), new PropertyMetadata(""));

    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingRow), new PropertyMetadata(null));

    public static readonly DependencyProperty FooterProperty =
        DependencyProperty.Register(nameof(Footer), typeof(object), typeof(SettingRow), new PropertyMetadata(null));

    public static readonly DependencyProperty IsFirstProperty =
        DependencyProperty.Register(nameof(IsFirst), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    static SettingRow()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(SettingRow), new FrameworkPropertyMetadata(typeof(SettingRow)));
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string? Description
    {
        get => (string?)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>Extra content under the description (a status line, a path).</summary>
    public object? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }

    public bool IsFirst
    {
        get => (bool)GetValue(IsFirstProperty);
        set => SetValue(IsFirstProperty, value);
    }
}

/// <summary>The Fluent icon of a navigation tab.</summary>
public static class Nav
{
    public static readonly DependencyProperty SymbolProperty =
        DependencyProperty.RegisterAttached("Symbol", typeof(Wpf.Ui.Controls.SymbolRegular), typeof(Nav),
            new FrameworkPropertyMetadata(Wpf.Ui.Controls.SymbolRegular.Empty));

    public static Wpf.Ui.Controls.SymbolRegular GetSymbol(DependencyObject element) => (Wpf.Ui.Controls.SymbolRegular)element.GetValue(SymbolProperty);

    public static void SetSymbol(DependencyObject element, Wpf.Ui.Controls.SymbolRegular value) => element.SetValue(SymbolProperty, value);
}
