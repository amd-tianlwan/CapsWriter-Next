using System.Diagnostics;
using System.Threading.Channels;
using CapsWriter.Asr;
using CapsWriter.Core.Audio;
using CapsWriter.Core.Config;
using CapsWriter.Core.Llm;
using CapsWriter.Platform.Dictation;
using CapsWriter.Platform.Input;
using CapsWriter.Platform.Output;

namespace CapsWriter.Platform.Audio;

/// <summary>Settings captured when a recording starts.</summary>
public sealed record RecorderSettings
{
    public double ThresholdSeconds { get; init; } = 0.3;
    public bool SaveAudio { get; init; } = true;
    public required string BaseDir { get; init; }
    public required string TempDir { get; init; }
    public required AsrSessionOptions Asr { get; init; }
    public AppConfig? Snapshot { get; init; }
    internal ICodexClient? Codex { get; init; }
    internal Func<AppConfig, SelectedText?, DirectContext?>? CandidateContext { get; init; }
    internal DirectProfile DirectProfile { get; init; } = DirectProfile.Default;
}

/// <summary>A finished recording: recognition is still running in <see cref="Recognition"/>; <paramref name="Edit"/> carries the local recording's selection lookup.</summary>
public sealed record RecordingInfo(DateTime Start, double Seconds, Task<AsrSessionResult> Recognition, RecordingWriter? Audio, EditRequest? Edit = null)
{
    /// <summary>A monotonically increasing identity within the recorder, independent of wall-clock time.</summary>
    public long RecordingId { get; init; }
    public AppConfig? Snapshot { get; init; }
    public DirectRecording? Direct { get; init; }
    public long ReleasedAt { get; init; } = Stopwatch.GetTimestamp();
    /// <summary>Revokes this recognition session without interrupting other work on its shared worker.</summary>
    public Action? CancelRecognition { get; init; }
}

/// <summary>
/// Turns hotkey presses and microphone blocks into recognition sessions, in order, on one consumer (the old
/// recorder's queue). Audio before the threshold is held back so a short press costs nothing; after it, blocks go
/// to the MP3 writer and, downmixed and decimated to 16 kHz, to the recognizer.
/// </summary>
public sealed class DictationRecorder : IDictationTrigger, IDisposable
{
    private const double TailSeconds = 0.08;

    private enum Kind { Begin, Warm, Data, Finish, Finalize, Cancel }

    private readonly record struct Message(Kind Kind, double Time, float[]? Samples = null, int Channels = 0, long Session = 0, IDisposable? Lease = null,
        EditRequest? Edit = null, TaskCompletionSource? Completion = null, long ReleasedAt = 0);

    private sealed class Session
    {
        public long Id;
        public IDisposable? Lease;
        public EditRequest? Edit;
        public double Start;
        public DateTime StartLocal;
        public double? FinishAt;
        public long ReleasedAt;
        public required RecorderSettings Settings;
        public AsrSession? Asr;
        public DirectRecording? Direct;
        public readonly Decimator Decimator = new();
        public readonly List<(float[] Samples, int Channels)> Cache = [];
        public RecordingWriter? Writer;
        public long Frames;
        public double LastLevel;
    }

    private readonly IAudioSource _mic;
    private readonly AsrWorker _asr;
    private readonly Func<RecorderSettings> _settings;
    private readonly Channel<Message> _queue = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _loop;
    private volatile bool _recording;
    private long _nextId;

    /// <summary>Recording started (raised on the recorder thread), with its identity, local time and selection lookup.</summary>
    public event Action<long, DateTime, EditRequest?>? Started;

    /// <summary>Microphone level (RMS) while recording, about 20 times a second.</summary>
    public event Action<float>? Level;

    /// <summary>Recording ended; await <see cref="RecordingInfo.Recognition"/> for the text.</summary>
    public event Action<RecordingInfo>? Finished;

    /// <summary>A press shorter than the threshold: nothing is recognized.</summary>
    public event Action? Cancelled;

    public Action<string>? Log { get; set; }

    public bool IsRecording => _recording;

    public DictationRecorder(IAudioSource mic, AsrWorker asr, Func<RecorderSettings> settings)
    {
        _mic = mic;
        _asr = asr;
        _settings = settings;
        _mic.Block += OnBlock;
        _loop = Task.Run(RunAsync);
    }

    private double Now => _clock.Elapsed.TotalSeconds;

    public void Begin(EditRequest? edit = null)
    {
        _recording = true;
        var lease = _mic.Acquire();
        if (!_queue.Writer.TryWrite(new Message(Kind.Begin, Now, Lease: lease, Edit: edit)))
            lease.Dispose();
    }

    public void Finish()
    {
        _recording = false;
        _queue.Writer.TryWrite(new Message(Kind.Finish, Now, ReleasedAt: Stopwatch.GetTimestamp()));
    }

    public void Cancel()
    {
        _recording = false;
        _queue.Writer.TryWrite(new Message(Kind.Cancel, Now));
    }

    /// <summary>Cancels the recording and waits until its queued audio and cancellation have been consumed.</summary>
    public Task CancelAndWaitAsync()
    {
        _recording = false;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite(new Message(Kind.Cancel, Now, Completion: completion)))
            completion.TrySetResult();
        return completion.Task;
    }

    private void OnBlock(float[] samples, int channels) =>
        _queue.Writer.TryWrite(new Message(Kind.Data, Now, samples, channels));

    private async Task RunAsync()
    {
        Session? session = null;
        await foreach (var msg in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                switch (msg.Kind)
                {
                    case Kind.Begin:
                        if (session is not null)
                            Complete(session);
                        session = StartSession(msg.Time, msg.Lease, msg.Edit);
                        if (session.Direct?.Fast == true)
                        {
                            long warmId = session.Id;
                            _ = Task.Delay(TimeSpan.FromSeconds(Math.Max(0, session.Settings.ThresholdSeconds - (Now - msg.Time))))
                                .ContinueWith(_ => _queue.Writer.TryWrite(new Message(Kind.Warm, Now, Session: warmId)), TaskScheduler.Default);
                        }
                        break;

                    case Kind.Warm when session?.Id == msg.Session && session.FinishAt == null:
                        session.Direct?.Warm();
                        break;

                    case Kind.Data when session is not null:
                        if (session.FinishAt is { } end && msg.Time >= end)
                        {
                            Complete(session);
                            session = null;
                        }
                        else
                        {
                            Process(session, msg);
                        }
                        break;

                    case Kind.Finish when session is not null && session.FinishAt is null:
                        session.FinishAt = msg.Time + TailSeconds;
                        session.ReleasedAt = msg.ReleasedAt;
                        session.Direct?.Finish();
                        long id = session.Id;
                        _ = Task.Delay(TimeSpan.FromSeconds(TailSeconds + 0.15))
                            .ContinueWith(_ => _queue.Writer.TryWrite(new Message(Kind.Finalize, Now, Session: id)), TaskScheduler.Default);
                        break;

                    case Kind.Finalize when session is not null && session.Id == msg.Session:
                        Complete(session);
                        session = null;
                        break;

                    case Kind.Cancel:
                        if (session is not null)
                        {
                            Discard(session);
                            session = null;
                            Cancelled?.Invoke();
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Recorder error: {ex}");
            }
            finally { msg.Completion?.TrySetResult(); }
        }
        if (session != null) Discard(session);
    }

    private static void Discard(Session session)
    {
        session.Lease?.Dispose();
        session.Edit?.Abandon();
        session.Asr?.Cancel();
        session.Direct?.Dispose();
        session.Writer?.Discard();
    }

    private Session StartSession(double time, IDisposable? lease, EditRequest? edit)
    {
        Session session;
        try
        {
            var settings = _settings();
            session = new Session
            {
                Id = ++_nextId,
                Lease = lease,
                Edit = edit,
                Start = time,
                StartLocal = DateTime.Now,
                Settings = settings,
                Asr = settings.Snapshot?.Llm.UseCodex == true ? null : _asr.StartSession(settings.Asr),
                Direct = settings.Snapshot is { Llm.UseCodex: true } cfg
                    ? settings.Codex is { } client
                        ? new DirectRecording(_asr, settings.Asr, client, cfg, settings.DirectProfile, edit?.Selection, settings.CandidateContext)
                        : new DirectRecording(_asr, settings.Asr)
                    : null,
            };
        }
        catch
        {
            lease?.Dispose();
            edit?.Abandon();
            throw;
        }
        Started?.Invoke(session.Id, session.StartLocal, edit);
        return session;
    }

    private void Process(Session s, Message msg)
    {
        if (msg.Time - s.Start < s.Settings.ThresholdSeconds)
        {
            s.Cache.Add((msg.Samples!, msg.Channels));
            return;
        }
        if (s.Cache.Count > 0)
        {
            foreach (var (samples, channels) in s.Cache)
                Feed(s, samples, channels);
            s.Cache.Clear();
        }
        Feed(s, msg.Samples!, msg.Channels);
    }

    private void Feed(Session s, float[] interleaved, int channels)
    {
        int frames = interleaved.Length / channels;
        if (s.Settings.SaveAudio && s.Writer is null)
        {
            try
            {
                s.Writer = new RecordingWriter(s.Settings.BaseDir, s.Settings.TempDir, s.StartLocal, channels) { Log = Log };
            }
            catch (Exception ex)
            {
                Log?.Invoke($"Cannot create the recording file: {ex.Message}");
            }
        }

        var mono = new float[frames];
        double energy = 0;
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++)
                sum += interleaved[f * channels + c];
            float v = sum / channels;
            mono[f] = v;
            energy += v * v;
        }

        if (s.Writer is { } writer)
            writer.Write(writer.Channels == channels ? interleaved : Remix(mono, writer.Channels));

        var samples = s.Decimator.Process(mono);
        if (s.Direct != null)
        {
            if (s.Edit?.Selection is { IsCompletedSuccessfully: true, Result.Status: SelectionStatus.Selected })
                s.Direct.ConfirmEdit();
            s.Direct.Append(samples);
        }
        else s.Asr!.Append(samples);
        s.Frames += frames;

        double t = s.Frames / (double)MicCapture.SampleRate;
        if (t - s.LastLevel >= 0.05 && frames > 0)
        {
            s.LastLevel = t;
            Level?.Invoke((float)Math.Sqrt(energy / frames));
        }
    }

    private static float[] Remix(float[] mono, int channels)
    {
        if (channels == 1)
            return mono;
        var output = new float[mono.Length * channels];
        for (int f = 0; f < mono.Length; f++)
        {
            for (int c = 0; c < channels; c++)
                output[f * channels + c] = mono[f];
        }
        return output;
    }

    private void Complete(Session s)
    {
        s.Lease?.Dispose();
        if (s.Cache.Count > 0)
        {
            foreach (var (samples, channels) in s.Cache)
                Feed(s, samples, channels);
            s.Cache.Clear();
        }
        s.Writer?.Complete();
        var recognition = s.Asr?.FinishAsync() ?? Task.FromResult(new AsrSessionResult { Text = "", RawText = "" });
        if (Finished is not { } finished)
        {
            s.Direct?.Dispose();
            return;
        }
        finished(new RecordingInfo(s.StartLocal, s.Frames / (double)MicCapture.SampleRate, recognition, s.Writer, s.Edit)
        {
            RecordingId = s.Id,
            ReleasedAt = s.ReleasedAt != 0 ? s.ReleasedAt : Stopwatch.GetTimestamp(),
            Snapshot = s.Settings.Snapshot,
            Direct = s.Direct,
            CancelRecognition = s.Asr != null ? s.Asr.Cancel : s.Direct != null ? s.Direct.Dispose : null,
        });
    }

    public void Dispose()
    {
        _mic.Block -= OnBlock;
        _queue.Writer.TryComplete();
        _loop.Wait(TimeSpan.FromSeconds(2));
    }
}
