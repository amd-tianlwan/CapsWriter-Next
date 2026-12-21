using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CapsWriter.App.Services;
using CapsWriter.App.Tray;
using CapsWriter.Core.Memory;
using CapsWriter.Core.Output;
using CapsWriter.Platform.Dictation;

namespace CapsWriter.App.Settings.Pages;

public sealed record HistoryRow(string Time, string Text, string? Tip, bool IsFirst)
{
    public string CopyName => $"复制 {Time} 的结果";
}

public sealed record HistoryDay(string Label, List<HistoryRow> Items);

/// <summary>语音记录: the recent outputs by day, each one copyable; and the recordings and diary switch.</summary>
public partial class HistoryPage : UserControl
{
    internal const int Shown = 200;
    private const double CollapsedHeight = 40;

    private SettingsContext _ctx = null!;
    private bool _loading, _stale = true, _listening, _settingSwitch;

    public HistoryPage()
    {
        InitializeComponent();
    }

    internal void Init(SettingsContext ctx)
    {
        _ctx = ctx;
        ShowSaveAudio();
        ctx.ExternalChange += ShowSaveAudio;
        Loaded += (_, _) => Listen(true);
        Unloaded += (_, _) => Listen(false);
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && _stale)
                _ = ReloadAsync();
        };
    }

    /// <summary>Follows new dictations while the page is shown.</summary>
    internal void Listen(bool on)
    {
        if (on == _listening)
            return;
        _listening = on;
        if (on)
            _ctx.Host.Pipeline.Updated += OnDictation;
        else
            _ctx.Host.Pipeline.Updated -= OnDictation;
    }

    private void OnDictation(DictationUpdate update)
    {
        if (update.Stage != DictationStage.Done)
            return;
        Dispatcher.BeginInvoke(() =>
        {
            _stale = true;
            if (IsVisible)
                _ = ReloadAsync();
        });
    }

    internal async Task ReloadAsync()
    {
        if (_loading)
            return;
        _loading = true;
        _stale = false;
        try
        {
            var history = _ctx.Host.History;
            var items = await Task.Run(() => history.Load());
            var (days, total) = Group(items, DateTime.Today);
            Days.ItemsSource = days;
            Empty.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
            MoreNote.Visibility = total > Shown ? Visibility.Visible : Visibility.Collapsed;
            MoreNote.Text = $"只显示最近 {Shown} 条，更早的在日记里。";
        }
        catch (Exception ex)
        {
            _ctx.ShowMessage("读取语音记录失败：" + ex.Message, true, null, null);
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>The newest <see cref="Shown"/> outputs, newest first, grouped by day.</summary>
    private static (List<HistoryDay> Days, int Total) Group(List<HistoryItem> items, DateTime today)
    {
        var days = HistoryDays.Group(items, today, Shown).Select(day => new HistoryDay(day.Label, day.Items.Select((x, i) =>
            new HistoryRow(x.Time.ToString("HH:mm"), x.Item.Output, Tip(x.Item), i == 0)).ToList()));
        return (days.ToList(), items.Count);
    }

    private static string? Tip(HistoryItem item) =>
        item.Source is { } source ? $"修改指令：{item.Asr}\n原文：{source}"
        : item.Polished && item.Asr != item.Output ? "识别原文：" + item.Asr
        : null;

    private void OnToggleText(object sender, MouseButtonEventArgs e)
    {
        if (sender is TextBlock text)
            text.MaxHeight = double.IsPositiveInfinity(text.MaxHeight) ? CollapsedHeight : double.PositiveInfinity;
    }

    private async void OnCopy(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not HistoryRow row)
            return;
        try
        {
            await _ctx.Host.Clipboard.SetTextAsync(row.Text);
            _ctx.ShowMessage("已复制", false, null, null);
        }
        catch (Exception ex)
        {
            _ctx.ShowMessage("复制失败：" + ex.Message, true, null, null);
        }
    }

    private void ShowSaveAudio()
    {
        _settingSwitch = true;
        SaveAudioSwitch.IsChecked = _ctx.Current.General.SaveAudio;
        _settingSwitch = false;
    }

    private void OnSaveAudioChanged(object sender, RoutedEventArgs e)
    {
        if (_settingSwitch || _ctx is null)
            return;
        bool on = SaveAudioSwitch.IsChecked == true;
        _ctx.Save(c => c.General.SaveAudio = on);
    }

    private void OnOpenSamples(object sender, RoutedEventArgs e) =>
        new SampleWindow(_ctx.Host.Pipeline.Samples, () => _ctx.Host.Pipeline.WaitForIdleAsync()) { Owner = Window.GetWindow(this) }.ShowDialog();

    private void OnOpenDiary(object sender, RoutedEventArgs e)
    {
        var folder = DiaryWriter.DayFolder(AppPaths.BaseDir, DateTime.Now);
        Directory.CreateDirectory(folder);
        var today = Path.Combine(folder, DateTime.Now.ToString("dd") + ".md");
        Shell.Open(File.Exists(today) ? today : folder);
    }
}
