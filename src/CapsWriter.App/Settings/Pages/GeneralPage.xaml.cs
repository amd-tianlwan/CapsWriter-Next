using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using CapsWriter.App.Services;
using CapsWriter.App.Tray;
using CapsWriter.Core.Config;
using CapsWriter.Core.Logging;
using Microsoft.Win32;

namespace CapsWriter.App.Settings.Pages;

/// <summary>通用: autostart, appearance, GPU, the speech model, the wizard, and about.</summary>
public partial class GeneralPage : UserControl
{
    private SettingsContext _ctx = null!;
    private bool _loading;

    public GeneralPage()
    {
        InitializeComponent();
    }

    internal static string Version
    {
        get
        {
            var version = typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            int plus = version.IndexOf('+');
            return plus >= 0 ? version[..plus] : version;
        }
    }

    internal void Init(SettingsContext ctx)
    {
        _ctx = ctx;
        AboutRow.Title = $"CapsWriter-Next {Version}".TrimEnd();
        ctx.ExternalChange += () => Load(ctx.Current);
        Load(ctx.Current);
    }

    private void Load(AppConfig cfg)
    {
        _loading = true;
        try
        {
            AutoStartSwitch.IsChecked = cfg.General.AutoStart;
            ThemeBox.SelectedItem = ThemeBox.Items.OfType<ComboBoxItem>().First(i => (string)i.Tag == cfg.General.Theme.ToString());
            GpuSwitch.IsChecked = cfg.Recognition.UseDirectML || cfg.Recognition.UseGpuDecoder;
            ModelDirText.Text = AppPaths.ModelDir(cfg);
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        bool on = AutoStartSwitch.IsChecked == true;
        try
        {
            Autostart.Apply(on);
        }
        catch (Exception ex)
        {
            FileLog.Warn($"Autostart: {ex.Message}");
        }
        _ctx.Save(c => c.General.AutoStart = on);
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _ctx is null || ThemeBox.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;
        var theme = Enum.Parse<AppTheme>(tag);
        ThemeService.Apply(theme);
        _ctx.Save(c => c.General.Theme = theme);
    }

    private void OnGpuChanged(object sender, RoutedEventArgs e)
    {
        if (_loading || _ctx is null)
            return;
        bool on = GpuSwitch.IsChecked == true;
        _ctx.Save(c =>
        {
            c.Recognition.UseDirectML = on;
            c.Recognition.UseGpuDecoder = on;
        }, notify: false);
        _ctx.ShowMessage("已保存，重启程序后生效", false, null, null);
    }

    private void OnChangeModelDir(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择包含 Qwen3-ASR-1.7B 模型文件的文件夹" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        if (CapsWriter.Asr.QwenAsrModel.MissingFiles(dialog.FolderName) is { Count: > 0 } missing)
        {
            _ctx.ShowMessage("这个文件夹里缺少：" + string.Join("、", missing), true, null, null);
            return;
        }
        var folder = dialog.FolderName;
        ModelDirText.Text = folder;
        _ctx.Save(c => c.Recognition.ModelDirectory = folder, notify: false);
        _ctx.ShowMessage("已保存，重启程序后生效", false, null, null);
    }

    private void OnRunWizard(object sender, RoutedEventArgs e) => _ctx.RunWizard();

    private void OnOpenFolder(object sender, RoutedEventArgs e) => Shell.Open(AppPaths.BaseDir);

    private void OnOpenLog(object sender, RoutedEventArgs e)
    {
        if (FileLog.FilePath is { } path && File.Exists(path))
            Shell.Open(path);
        else
            Shell.Open(AppPaths.LogDir);
    }
}
