using System;
using System.Windows;

namespace CapsWriter.App.Wizard;

public partial class WizardWindow
{
    /// <summary>Deterministic visual fixtures; no model, microphone, hook or network is started.</summary>
    internal void PreviewScenario(string scenario)
    {
        if (!_preview) throw new InvalidOperationException("Visual fixtures require preview mode.");
        PreparationBanner.Visibility = Visibility.Collapsed;
        ShowModelError(null);
        switch (scenario)
        {
            case "download":
                ShowStep(0);
                PreparationBanner.Visibility = Visibility.Visible;
                PreparationProgress.IsIndeterminate = false;
                PreparationProgress.Value = 42;
                PreparationText.Text = "下载模型 · 783 / 1865 MB，可以继续填写其他设置";
                ModelStatus.Text = "正在自动下载 Qwen3-ASR-1.7B q5 模型";
                break;
            case "download-error":
                ShowStep(0);
                PreparationBanner.Visibility = Visibility.Visible;
                PreparationText.Text = "模型准备失败，请重试或选择已有模型";
                ShowModelError("网络连接中断。已下载的部分会保留，重试后继续下载。");
                break;
            case "model-error":
                ShowStep(4);
                ShowPracticeModelFailure();
                DictationStatus.Text = "语音模型加载失败。可以查看模型准备进行修复，或跳过练习。";
                break;
            case "recording":
                ShowStep(4);
                DictationStatus.Text = "正在听，请说话… 00:04";
                DictationRecord.Content = "结束录音";
                DictationLevel.Value = 0.67;
                break;
            case "dictation-result":
                ShowStep(4);
                DictationText.Text = "明天下午三点，讨论一下模型推理优化的进展。";
                DictationStatus.Text = "已识别并整理，文字只出现在练习框中。";
                break;
            case "editing":
                ShowStep(5);
                CommandText.SelectAll();
                CommandStatus.Text = "AI 正在执行修改要求：“翻译成英文”…";
                break;
            case "edit-result":
                ShowStep(5);
                CommandText.Text = "Tomorrow afternoon, we will review our progress on model inference optimization and plan the next experiments.";
                CommandStatus.Text = "已修改，只有选中的文字被替换。";
                break;
            case "answer":
                ShowStep(5);
                CommandText.Text = CommandSample;
                CommandStatus.Text = "回答 · 原文保持不变";
                CommandAnswer.Text = "这段话安排了两件事：讨论推理优化进展，以及确认后续实验。";
                break;
        }
    }
}
