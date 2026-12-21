using System.Windows;

namespace CapsWriter.App.Controls;

/// <summary>The grey hint a SettingsTextBox shows where typing starts while it is empty.</summary>
public static class TextHint
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(TextHint), new FrameworkPropertyMetadata(""));

    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);

    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);
}
