using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using CapsWriter.App.Tray;
using CapsWriter.Core.Memory;
using Microsoft.Win32;

namespace CapsWriter.App.Settings.Pages;

public partial class SampleWindow : Window
{
    private readonly DictationSamples _samples;
    private List<DictationSample> _matches = [];
    private int _request;
    private readonly Func<Task>? _waitForRecording;

    public SampleWindow(DictationSamples samples, Func<Task>? waitForRecording = null)
    {
        _samples = samples;
        _waitForRecording = waitForRecording;
        InitializeComponent();
        Loaded += async (_, _) => await Find();
    }

    private async Task Find(string? selected = null)
    {
        string app = AppFilter.Text.Trim(), keyword = Words.Text.Trim(), time = TimeFilter.Text.Trim();
        int request = ++_request;
        try
        {
            if (_waitForRecording != null) await _waitForRecording();
            var rows = await Task.Run(() => { _samples.Initialize(); return _samples.Search(app, keyword, time); });
            if (request != _request) return;
            _matches = rows;
            Matches.ItemsSource = rows;
            Matches.SelectedItem = rows.FirstOrDefault(s => s.Id == selected) ?? rows.FirstOrDefault();
            Feedback.Text = $"找到 {rows.Count} 条听写，按时间从新到旧排列。";
            ShowSelection();
        }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private void OnSelected(object sender, SelectionChangedEventArgs e) => ShowSelection();
    private void ShowSelection()
    {
        var s = Matches.SelectedItem as DictationSample;
        Metadata.Text = s == null ? "" : $"{s.Time:yyyy-MM-dd HH:mm:ss}  {s.App}  {s.Scene}  {s.StatusText}  {s.Detail}\n{s.Id}  版本 {s.Version ?? "旧版未知"}";
        Raw.Text = s?.Raw ?? (s?.LegacyTime != null ? "旧版只保留了以下润色前文字：\n" + s.Input : s == null ? "" : "没有识别稿");
        InputText.Text = s?.Input ?? "";
        FinalText.Text = s?.Output ?? "";
        Heard.Clear();
        Expected.Clear();
        Notes.Text = string.Join("\n", (s?.Corrections ?? []).Select(c => $"{c.Heard} → {c.Expected}"));
        try
        {
            Play.IsEnabled = s != null && _samples.PlayableAudio(s) != null;
            Play.Content = Play.IsEnabled ? "播放原始录音" : s?.AudioExpired == true ? "录音已按条数清理" : "无可用录音";
        }
        catch (Exception ex) { Play.IsEnabled = false; Feedback.Text = ex.Message; }
    }

    private async void SearchClick(object sender, RoutedEventArgs e) => await Find();
    private async void WaveClick(object sender, RoutedEventArgs e)
    {
        AppFilter.Text = "Wave";
        Words.Clear();
        TimeFilter.Clear();
        await Find();
    }

    private void PlayClick(object sender, RoutedEventArgs e)
    {
        try { if (Matches.SelectedItem is DictationSample s && _samples.PlayableAudio(s) is { } path) Shell.Open(path); }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private async void ExportClick(object sender, RoutedEventArgs e)
    {
        var save = new SaveFileDialog { Filter = "JSON Lines (*.jsonl)|*.jsonl", FileName = $"听写评测-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl" };
        if (save.ShowDialog(this) != true) return;
        var rows = _matches;
        try { await Task.Run(() => _samples.Export(save.FileName, rows, overwrite: true)); Feedback.Text = $"已导出 {rows.Count} 条到 {save.FileName}"; }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }

    private async void AnnotateClick(object sender, RoutedEventArgs e)
    {
        if (Matches.SelectedItem is not DictationSample s) return;
        string heard = Heard.Text, expected = Expected.Text;
        try { await Task.Run(() => _samples.Annotate(s.Id, heard, expected)); await Find(s.Id); Feedback.Text = "已保存片段标注"; }
        catch (Exception ex) { Feedback.Text = ex.Message; }
    }
}
