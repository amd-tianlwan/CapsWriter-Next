using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CapsWriter.App.Services;
using CapsWriter.Asr;
using CapsWriter.Core.Logging;
using CapsWriter.Platform.Files;
using CapsWriter.Platform.Models;

namespace CapsWriter.App.Wizard;

public partial class WizardWindow
{
    private static readonly HttpClient ModelHttp = new() { Timeout = TimeSpan.FromMinutes(30) };
    private CancellationTokenSource? _modelStop;
    private Task? _modelTask, _copyTask;
    private bool _preparing, _practiceModelFailed, _preparationFailed;

    private async Task PrepareInitialModelAsync()
    {
        if (_practiceOnly) return;
        try
        {
            ModelDownloader.RecoverInstallation(AppPaths.ModelDir(_config));
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CAPSWRITER_MODEL_DIR")))
                ModelDownloader.RecoverInstallation(AppPaths.DefaultModelDir);
        }
        catch (Exception ex)
        {
            _preparationFailed = true;
            PreparationBanner.Visibility = Visibility.Visible;
            PreparationText.Text = "模型安装尚未恢复，请重试或选择其他模型目录";
            ShowModelError("恢复模型安装失败：" + ex.Message);
            RefreshModel();
            return;
        }
        if (!ModelReady && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CAPSWRITER_MODEL_DIR"))
            && QwenAsrModel.IsReady(AppPaths.DefaultModelDir))
            _config.Recognition.ModelDirectory = "";
        RefreshModel();
        if (ModelReady)
            await HydrateModelAsync();
        else if (AppPaths.OldModelDir() is null)
            await StartModelPreparationAsync(download: true);
    }

    private Task HydrateModelAsync() => StartModelPreparationAsync(download: false);

    private Task StartModelPreparationAsync(bool download, bool force = false)
    {
        if (_preparing || _preview || _closing || _copying) return _modelTask ?? Task.CompletedTask;
        _modelStop?.Dispose();
        _modelStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _modelTask = PrepareModelCoreAsync(download, force, _modelStop.Token);
        return _modelTask;
    }

    private async Task PrepareModelCoreAsync(bool download, bool force, CancellationToken cancellation)
    {
        _preparing = true;
        _preparationFailed = false;
        ShowModelError(null);
        PreparationBanner.Visibility = Visibility.Visible;
        CancelDownloadButton.Visibility = Visibility.Visible;
        PreparationText.Text = download ? "正在准备语音模型，可以继续填写其他设置…" : "正在检查本机语音模型…";
        PreparationProgress.IsIndeterminate = true;
        RefreshModel();
        try
        {
            string target = AppPaths.ModelDir(_config);
            if (download)
            {
                var progress = new Progress<ModelDownloadProgress>(p =>
                {
                    if (_closing || cancellation.IsCancellationRequested) return;
                    string stage = p.Stage switch
                    {
                        ModelDownloadStage.Downloading => "下载模型",
                        ModelDownloadStage.Verifying => "校验下载文件",
                        ModelDownloadStage.Extracting => "解压模型",
                        ModelDownloadStage.Installing => "安装模型",
                        _ => "模型已准备好",
                    };
                    bool sized = p.TotalBytes is > 0;
                    PreparationProgress.IsIndeterminate = !sized;
                    if (sized) PreparationProgress.Value = Math.Clamp(p.BytesCompleted * 100.0 / p.TotalBytes!.Value, 0, 100);
                    PreparationText.Text = sized
                        ? $"{stage} · {p.BytesCompleted / 1048576.0:F0} / {p.TotalBytes / 1048576.0:F0} MB"
                        : stage;
                });
                await new ModelDownloader(ModelHttp).DownloadAndInstallAsync(target,
                    Path.Combine(AppPaths.LocalDir, "model-downloads"), progress, cancellation, forceDownload: force);
            }
            else
            {
                var cloud = QwenAsrModel.Files.Select(f => Path.Combine(target, f)).Where(OneDriveFiles.IsCloudOnly).ToList();
                if (cloud.Count > 0)
                {
                    IProgress<(long done, long total)> progress = new Progress<(long done, long total)>(p =>
                    {
                        if (_closing || cancellation.IsCancellationRequested) return;
                        PreparationText.Text = $"从 OneDrive 下载模型 · {(p.total > 0 ? p.done * 100 / p.total : 0)}%";
                        PreparationProgress.IsIndeterminate = p.total <= 0;
                        if (p.total > 0) PreparationProgress.Value = p.done * 100.0 / p.total;
                    });
                    await OneDriveFiles.DownloadAsync(cloud, (done, total) => progress.Report((done, total)), cancellation);
                }
            }
            OneDriveFiles.Pin(target);
            _practiceModelFailed = false;
            PreparationText.Text = "语音模型已准备好";
            PreparationProgress.IsIndeterminate = false;
            PreparationProgress.Value = 100;
        }
        catch (OperationCanceledException)
        {
            _preparationFailed = true;
            PreparationText.Text = "模型准备已暂停，点击“下载模型”继续";
            PreparationProgress.IsIndeterminate = false;
        }
        catch (Exception ex)
        {
            _preparationFailed = true;
            PreparationText.Text = "模型准备失败，请返回模型页重试或选择已有模型";
            ShowModelError(ex is HttpRequestException
                ? "无法下载模型，请检查网络后重试；也可以选择已经下载的模型文件夹。"
                : "模型准备失败：" + ex.Message);
            FileLog.Warn("Preparing speech model: " + ex.Message);
            PreparationProgress.IsIndeterminate = false;
        }
        finally
        {
            _preparing = false;
            CancelDownloadButton.Visibility = Visibility.Collapsed;
            RefreshModel();
        }
    }

    private async void OnDownloadModel(object sender, RoutedEventArgs e) => await StartModelPreparationAsync(download: !ModelReady);
    private void OnCancelDownload(object sender, RoutedEventArgs e) => _modelStop?.Cancel();
    private void OnGoModel(object sender, RoutedEventArgs e) => ShowStep(0);
    private async void OnRepairModel(object sender, RoutedEventArgs e)
    {
        string target = AppPaths.ModelDir(_config);
        LeavePractice();
        await _practiceCleanup;
        if (_closing || _step != 0 || !string.Equals(target, AppPaths.ModelDir(_config), StringComparison.OrdinalIgnoreCase)) return;
        await StartModelPreparationAsync(download: true, force: true);
    }
}
