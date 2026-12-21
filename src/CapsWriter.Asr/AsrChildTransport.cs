using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using CapsWriter.Asr.Native;

namespace CapsWriter.Asr;

/// <summary>A single hidden copy of the app. Inherited pipes cannot be connected to by another process.</summary>
public sealed class AsrChildTransport : IAsrTransport
{
    private readonly Process _process;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly string _generation = Guid.NewGuid().ToString("N");
    private readonly SafeFileHandle? _job;
    private long _nextId;
    private int _disposed;
    private AsrTeardownException? _stopFailure;
    public int ProcessId => _process.Id;
    public AsrEngineInfo Info { get; private set; } = new(false, false, "加载中");

    public AsrChildTransport(string executable, string nativeDirectory, QwenAsrOptions options, TimeSpan startupTimeout,
        Action<string>? log = null, string? diagnostic = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add("--asr-worker");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _process = Process.Start(start) ?? throw new AsrInferenceException("无法启动识别子进程");
        _input = _process.StandardInput.BaseStream;
        _output = _process.StandardOutput.BaseStream;
        _ = Task.Run(async () =>
        {
            try
            {
                while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                    log?.Invoke("[asr child] " + line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
        try
        {
            if (OperatingSystem.IsWindows()) _job = ChildJob.Attach(_process);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(startupTimeout);
            AsrProtocol.WriteAsync(_input, new AsrHello(AsrProtocol.Version, _generation, nativeDirectory, options, diagnostic), timeout.Token).WaitAsync(timeout.Token).GetAwaiter().GetResult();
            var ready = AsrProtocol.ReadAsync<AsrReady>(_output, timeout.Token).WaitAsync(timeout.Token).GetAwaiter().GetResult();
            if (ready.Version != AsrProtocol.Version || ready.Generation != _generation)
                throw new InvalidDataException("ASR worker protocol mismatch.");
            if (ready.Error is not null) throw new AsrInferenceException(ready.Error);
            Info = ready.Info ?? throw new InvalidDataException("ASR worker did not report its backend.");
        }
        catch (OperationCanceledException ex)
        {
            Dispose();
            if (cancellation.IsCancellationRequested) throw new OperationCanceledException(cancellation);
            throw new TimeoutException("语音模型加载超时", ex);
        }
        catch { Dispose(); throw; }
    }

    public SegmentResult Decode(float[] audio, string? context, string? language, TimeSpan timeout, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellation.ThrowIfCancellationRequested();
        var bytes = new byte[checked(audio.Length * sizeof(float))];
        Buffer.BlockCopy(audio, 0, bytes, 0, bytes.Length);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        long id = Interlocked.Increment(ref _nextId);
        try
        {
            AsrProtocol.WriteAsync(_input, new AsrCommand(AsrProtocol.Version, _generation, id, "decode", context, language, bytes), deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult();
            var reply = AsrProtocol.ReadAsync<AsrReply>(_output, deadline.Token).WaitAsync(deadline.Token).GetAwaiter().GetResult();
            if (reply.Version != AsrProtocol.Version || reply.Generation != _generation || reply.Id != id)
                throw new InvalidDataException("Unexpected ASR response identity.");
            if (reply.Error is not null)
            {
                if (reply.InvalidRequest) throw new ArgumentException(reply.Error);
                throw new AsrInferenceException(reply.Error);
            }
            return reply.Result ?? throw new InvalidDataException("ASR response has no result.");
        }
        catch (ArgumentException)
        {
            // A rejected request never submitted native work; the child is healthy and keeps serving.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            Dispose();
            if (cancellation.IsCancellationRequested) throw new OperationCanceledException(cancellation);
            throw new TimeoutException("语音识别子进程无响应", ex);
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            if (_stopFailure is { } failed) throw failed;
            return;
        }
        Exception? stopError = null;
        bool WaitForExit()
        {
            try { return _process.WaitForExit(3000); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            { stopError = ex; return false; }
        }
        bool exited = false;
        try
        {
            try { _input.Dispose(); }
            catch (IOException ex) { stopError = ex; }
            exited = WaitForExit();
            if (!exited)
            {
                try { _process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                { stopError = ex; }
            }
            // Closing a kill-on-close job is a second termination mechanism. Verify exit after it, too.
            _job?.Dispose();
            if (!exited) exited = WaitForExit();
        }
        finally
        {
            _job?.Dispose();
            _output.Dispose();
            _process.Dispose();
        }
        if (!exited)
        {
            _stopFailure = new AsrTeardownException("识别子进程无法退出，已停止自动恢复；请重启软件", stopError);
            throw _stopFailure;
        }
    }
}

/// <summary>The child never initializes app services, touches user configuration or creates windows.</summary>
public static class AsrChildHost
{
    public static int Run(int parentId)
    {
        // This also handles a parent dying during startup, before job assignment completes.
        _ = Task.Run(async () =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentId);
                await parent.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (ArgumentException) { }
            Environment.Exit(0);
        });
        return ServeAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(),
            hello =>
            {
                NativeRuntime.Initialize(hello.NativeDirectory);
                LlamaBackend.Log = (level, text) =>
                {
                    if (level is 3 or 4)
                        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                            Console.Error.WriteLine((level == 4 ? "[ERROR] " : "[WARN] ") + line);
                };
                return QwenAsrEngine.Load(hello.Options with { AllowCpuFallback = false }, message => Console.Error.WriteLine("[INFO] " + message));
            }).GetAwaiter().GetResult();
    }

    internal static Task<int> ServeAsync(Stream input, Stream output, Func<AsrHello, IAsrEngine> load)
        => Task.Factory.StartNew(() => Serve(input, output, load), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static int Serve(Stream input, Stream output, Func<AsrHello, IAsrEngine> load)
    {
        AsrHello hello;
        IAsrEngine? engine = null;
        try
        {
            hello = AsrProtocol.ReadAsync<AsrHello>(input, CancellationToken.None).GetAwaiter().GetResult();
            if (hello.Version != AsrProtocol.Version) throw new InvalidDataException("ASR protocol version mismatch.");
            try
            {
                if (hello.Diagnostic == "crash-start") Environment.Exit(71);
                if (hello.Diagnostic == "hang-start") Thread.Sleep(Timeout.Infinite);
                engine = hello.Diagnostic is null ? load(hello) : new DiagnosticEngine();
                AsrProtocol.WriteAsync(output, new AsrReady(AsrProtocol.Version, hello.Generation, engine.Info, null), CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                AsrProtocol.WriteAsync(output, new AsrReady(AsrProtocol.Version, hello.Generation, null, ex.Message), CancellationToken.None).GetAwaiter().GetResult();
                return 2;
            }
            while (true)
            {
                AsrCommand command;
                try { command = AsrProtocol.ReadAsync<AsrCommand>(input, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (EndOfStreamException) { return 0; }
                if (command.Version != AsrProtocol.Version || command.Generation != hello.Generation || command.Kind != "decode")
                    return 3;
                try
                {
                    if (hello.Diagnostic == "crash") Environment.Exit(72);
                    if (hello.Diagnostic == "hang") Thread.Sleep(Timeout.Infinite);
                    var bytes = command.Audio ?? throw new ArgumentException("Missing ASR audio.");
                    if (bytes.Length == 0 || bytes.Length % sizeof(float) != 0 || bytes.Length > 80 * 16000 * sizeof(float))
                        throw new ArgumentException("Invalid ASR audio length.");
                    var samples = new float[bytes.Length / sizeof(float)];
                    Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
                    if (samples.Any(value => !float.IsFinite(value))) throw new ArgumentException("Invalid ASR audio sample.");
                    var result = engine.DecodeSegment(samples, command.Context, command.Language);
                    AsrProtocol.WriteAsync(output, new AsrReply(AsrProtocol.Version, hello.Generation, command.Id, result, null), CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    AsrProtocol.WriteAsync(output, new AsrReply(AsrProtocol.Version, hello.Generation, command.Id, null, ex.Message,
                        ex is ArgumentException), CancellationToken.None).GetAwaiter().GetResult();
                    // Native failure poisons the whole process; the parent alone decides whether to rebuild it.
                    if (ex is not ArgumentException) return 4;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { return 5; }
        finally { engine?.Dispose(); }
    }

    private sealed class DiagnosticEngine : IAsrEngine
    {
        public DateTime LastUsedUtc => DateTime.UtcNow;
        public AsrEngineInfo Info => new(false, false, "IPC diagnostic");
        public SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default)
            => new() { Text = "诊断成功", AudioSeconds = audio.Length / 16000.0 };
        public void Warmup() { }
        public void Dispose() { }
    }
}

internal static partial class ChildJob
{
    public static SafeFileHandle Attach(Process process)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        try
        {
            var limits = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 } };
            if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimit>())
                || !AssignProcessToJobObject(job, process.Handle))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return job;
        }
        catch { job.Dispose(); throw; }
    }
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimit
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public IoCounters Io;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimit info, uint length);
    [LibraryImport("kernel32", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
}
