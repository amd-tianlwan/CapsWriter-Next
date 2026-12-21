using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows.Threading;
using CapsWriter.App.Services;
using CapsWriter.Core.Config;
using CapsWriter.Core.Logging;

namespace CapsWriter.App.Settings;

/// <summary>
/// What the settings pages share: the running app, and saving. Every change applies right away; changes made in
/// quick succession (typing, flipping several switches) are written to config.json together.
/// </summary>
internal sealed class SettingsContext
{
    private readonly List<Action<AppConfig>> _pending = [];
    private readonly DispatcherTimer _timer;
    private bool _flushing, _notifyPending;

    public AppHost Host { get; }

    /// <summary>Snackbar of the settings window: message, error flag, optional action label and callback.</summary>
    public Action<string, bool, string?, Action?> ShowMessage { get; set; } = (_, _, _, _) => { };

    public Action RunWizard { get; set; } = () => { };
    public Action RunPractice { get; set; } = () => { };

    /// <summary>Transcribes the given audio or video files; with none, asks for them first.</summary>
    public Action<string[]> Transcribe { get; set; } = _ => { };

    /// <summary>
    /// The settings were changed by something else (tray menu, daily learning) while the window is open. Queued
    /// changes of the pages are written first, so reloading from <see cref="Current"/> loses nothing.
    /// </summary>
    public event Action? ExternalChange;

    public SettingsContext(AppHost host, Dispatcher dispatcher)
    {
        Host = host;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(450), DispatcherPriority.Background, (_, _) => Flush(), dispatcher);
        _timer.Stop();
        host.Config.Changed += OnConfigChanged;
    }

    public AppConfig Current => Host.Config.Current;

    /// <summary>Queues a change to the settings; <paramref name="notify"/> shows "已保存" once the batch is written.</summary>
    public void Save(Action<AppConfig> change, bool notify = true)
    {
        _pending.Add(change);
        _notifyPending |= notify;
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>Writes the queued changes now (the timer fired, or the window is closing).</summary>
    public void Flush()
    {
        _timer.Stop();
        if (_pending.Count == 0)
            return;
        var changes = _pending.ToArray();
        _pending.Clear();
        bool notify = _notifyPending;
        _notifyPending = false;
        try
        {
            if (!Changes(changes))
                return;
            _flushing = true;
            Host.Config.Update(c =>
            {
                foreach (var change in changes)
                    change(c);
            });
            if (notify)
                ShowMessage("已保存", false, null, null);
        }
        catch (Exception ex)
        {
            FileLog.Error($"Saving settings failed: {ex}");
            ShowMessage("保存失败：" + ex.Message, true, null, null);
        }
        finally
        {
            _flushing = false;
        }
    }

    /// <summary>Whether the queued changes alter anything (leaving a text box without editing it saves nothing).</summary>
    private bool Changes(Action<AppConfig>[] changes)
    {
        var probe = ConfigStore.Clone(Current);
        foreach (var change in changes)
            change(probe);
        return JsonSerializer.Serialize(probe, ConfigStore.JsonOptions) != JsonSerializer.Serialize(Current, ConfigStore.JsonOptions);
    }

    private void OnConfigChanged(AppConfig config)
    {
        if (_flushing)
            return;
        _timer.Dispatcher.BeginInvoke(() =>
        {
            Flush();
            ExternalChange?.Invoke();
        });
    }

    public void Detach()
    {
        Flush();
        Host.Config.Changed -= OnConfigChanged;
    }
}
