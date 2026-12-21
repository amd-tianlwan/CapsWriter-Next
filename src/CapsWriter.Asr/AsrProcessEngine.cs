using System.Diagnostics;

namespace CapsWriter.Asr;

public enum AsrBackendMode { Gpu, Cpu }

/// <summary>One GPU rebuild for the lifetime of a supervisor; CPU fallback is sticky.</summary>
public sealed class AsrRecoveryPolicy(bool gpuRequested)
{
    public AsrBackendMode Mode { get; private set; } = gpuRequested ? AsrBackendMode.Gpu : AsrBackendMode.Cpu;
    public bool GpuRebuildUsed { get; private set; }
    public bool TryRecover()
    {
        if (Mode == AsrBackendMode.Cpu) return false;
        if (!GpuRebuildUsed) GpuRebuildUsed = true;
        else Mode = AsrBackendMode.Cpu;
        return true;
    }
}

public interface IAsrTransport : IDisposable
{
    AsrEngineInfo Info { get; }
    SegmentResult Decode(float[] audio, string? context, string? language, TimeSpan timeout, CancellationToken cancellation);
}

/// <summary>Retains the current segment while a failed child is replaced; retries never duplicate committed text.</summary>
public sealed class AsrProcessEngine : IAsrEngine, IInterruptibleAsrEngine
{
    private readonly QwenAsrOptions _options;
    private readonly Func<QwenAsrOptions, TimeSpan, CancellationToken, IAsrTransport> _start;
    private readonly AsrRecoveryPolicy _policy;
    private readonly Action<string>? _log;
    private readonly Action<string?>? _recovery;
    private readonly TimeProvider _time;
    private IAsrTransport? _transport;
    private volatile bool _disposed;
    private AsrTeardownException? _fatalStop;
    public DateTime LastUsedUtc { get; private set; } = DateTime.UtcNow;
    public AsrEngineInfo Info => _transport?.Info ?? new(false, false, "恢复中");
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(120);
    public static readonly TimeSpan SegmentDeadline = TimeSpan.FromSeconds(600);

    public AsrProcessEngine(QwenAsrOptions options, Func<QwenAsrOptions, TimeSpan, IAsrTransport> start,
        Action<string>? log = null, Action<string?>? recovery = null, TimeProvider? time = null)
        : this(options, (o, timeout, _) => start(o, timeout), log, recovery, time) { }

    public AsrProcessEngine(QwenAsrOptions options, Func<QwenAsrOptions, TimeSpan, CancellationToken, IAsrTransport> start,
        Action<string>? log = null, Action<string?>? recovery = null, TimeProvider? time = null, CancellationToken startupCancellation = default)
    {
        _options = options;
        _start = start;
        _log = log;
        _recovery = recovery;
        _time = time ?? TimeProvider.System;
        _policy = new(options.UseDirectML || options.UseGpuDecoder);
        try { EnsureTransport(_time.GetTimestamp(), startupCancellation); }
        catch { Dispose(); throw; }
    }

    private TimeSpan Remaining(long started)
    {
        var remaining = SegmentDeadline - _time.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero) throw new TimeoutException("识别与恢复已超时，请重试");
        return remaining;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private void EnsureTransport(long started, CancellationToken cancellation)
    {
        while (_transport is null)
        {
            if (_fatalStop is { } fatal) throw fatal;
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var options = _policy.Mode == AsrBackendMode.Cpu
                    ? _options with { UseDirectML = false, UseGpuDecoder = false } : _options;
                var launch = _time.GetTimestamp();
                var transport = _start(options, Min(StartupTimeout, Remaining(started)), cancellation);
                if (_disposed || cancellation.IsCancellationRequested)
                {
                    try { transport.Dispose(); }
                    catch (Exception ex)
                    {
                        _fatalStop = ex as AsrTeardownException ?? new AsrTeardownException("识别子进程无法退出，已停止自动恢复；请重启软件", ex);
                        throw _fatalStop;
                    }
                    cancellation.ThrowIfCancellationRequested();
                    throw new ObjectDisposedException(nameof(AsrProcessEngine));
                }
                _transport = transport;
                _log?.Invoke($"ASR transport ready: mode={_policy.Mode}, ms={_time.GetElapsedTime(launch).TotalMilliseconds:F0}");
                _recovery?.Invoke(null);
            }
            catch (Exception ex) when (Recoverable(ex) && _time.GetElapsedTime(started) < SegmentDeadline)
            {
                if (!Recover(ex)) throw;
            }
        }
    }

    private static bool Recoverable(Exception exception) => exception is not ArgumentException
        and not OperationCanceledException and not ObjectDisposedException and not FileNotFoundException and not DirectoryNotFoundException and not AsrTeardownException;

    private bool Recover(Exception exception)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        StopTransport();
        if (!_policy.TryRecover()) return false;
        string detail = _policy.Mode == AsrBackendMode.Gpu ? "GPU 识别异常，正在重新加载" : "GPU 恢复失败，正在切换 CPU";
        _log?.Invoke($"{detail}: {exception.GetType().Name}: {exception.Message}");
        _recovery?.Invoke(detail);
        return true;
    }

    public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
    {
        if (_fatalStop is { } fatal) throw fatal;
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancel.ThrowIfCancellationRequested();
        if (audio.IsEmpty || audio.Length > 80 * QwenAsrEngine.SampleRate) throw new AsrInputException("语音长度不在单段识别范围内");
        foreach (float value in audio)
            if (!float.IsFinite(value)) throw new AsrInputException("语音包含无效采样值");
        var retained = audio.ToArray();
        var started = _time.GetTimestamp();
        while (true)
        {
            try
            {
                cancel.ThrowIfCancellationRequested();
                EnsureTransport(started, cancel);
                cancel.ThrowIfCancellationRequested();
                var seconds = audio.Length / (double)QwenAsrEngine.SampleRate;
                var timeout = _policy.Mode == AsrBackendMode.Gpu ? TimeSpan.FromSeconds(60)
                    : TimeSpan.FromSeconds(Math.Clamp(4 * seconds, 120, 360));
                var result = _transport!.Decode(retained, context, language, Min(timeout, Remaining(started)), cancel);
                if (result.Decode.Failed || result.Decode.Aborted) throw new AsrInferenceException("语音解码失败");
                LastUsedUtc = DateTime.UtcNow;
                return result;
            }
            catch (AsrTeardownException ex)
            {
                _fatalStop = ex;
                _transport = null;
                throw;
            }
            catch (OperationCanceledException)
            {
                _log?.Invoke("ASR decode cancelled, stopping transport");
                StopTransport();
                _recovery?.Invoke(null);
                throw;
            }
            catch (TimeoutException) when (_time.GetElapsedTime(started) >= SegmentDeadline) { throw; }
            catch (Exception ex) when (Recoverable(ex))
            {
                if (!Recover(ex)) throw new AsrInferenceException("语音识别失败，恢复未成功", ex);
            }
        }
    }

    private void StopTransport()
    {
        var transport = Interlocked.Exchange(ref _transport, null);
        try { transport?.Dispose(); }
        catch (Exception ex)
        {
            _fatalStop = ex as AsrTeardownException ?? new AsrTeardownException("识别子进程无法退出，已停止自动恢复；请重启软件", ex);
            throw _fatalStop;
        }
    }

    // The child already warms up before Ready; a real request wakes idle hardware without another queued decode.
    public void Warmup() { }
    public void Interrupt() => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopTransport();
    }
}
