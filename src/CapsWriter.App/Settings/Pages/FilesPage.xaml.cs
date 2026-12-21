using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using CapsWriter.Platform.Audio;
using Microsoft.Win32;

namespace CapsWriter.App.Settings.Pages;

/// <summary>文件转录: drop or pick audio and video files; regenerate subtitles from an edited txt.</summary>
public partial class FilesPage : UserControl
{
    private SettingsContext _ctx = null!;

    public FilesPage()
    {
        InitializeComponent();
    }

    internal void Init(SettingsContext ctx)
    {
        _ctx = ctx;
        void Refresh() => ModeNote.Text = ctx.Current.Llm.UseCodex
            ? "Codex 将分段接收音轨并转录全部说话者。不会发送视频画面，中断后需从头转录。"
            : "使用本机千问将音视频文件转成文字和字幕。";
        Refresh();
        IsVisibleChanged += (_, _) => Refresh();
        ctx.ExternalChange += Refresh;
    }

    private static string[] DroppedFiles(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] paths ? paths.Where(File.Exists).ToArray() : [];

    private void OnDragOver(object sender, DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        if (files)
            DropBorder.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentFillColorDefaultBrush");
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) =>
        DropBorder.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "ControlStrokeColorSecondaryBrush");

    private void OnDrop(object sender, DragEventArgs e)
    {
        OnDragLeave(sender, e);
        var files = DroppedFiles(e);
        if (files.Length > 0)
            _ctx.Transcribe(files);
    }

    private void OnPick(object sender, RoutedEventArgs e) => _ctx.Transcribe([]);

    private void OnRegenerate(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "转录的 txt|*.txt" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        try
        {
            var srt = FileTranscriber.RegenerateSrt(dialog.FileName);
            _ctx.ShowMessage("已生成 " + Path.GetFileName(srt), false, null, null);
        }
        catch (Exception ex)
        {
            _ctx.ShowMessage(ex.Message, true, null, null);
        }
    }
}
