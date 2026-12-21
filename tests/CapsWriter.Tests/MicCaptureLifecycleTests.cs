using System.Collections.Concurrent;
using CapsWriter.Platform.Audio;
using NAudio.Wave;

namespace CapsWriter.Tests;

public sealed class MicCaptureLifecycleTests
{
    private static readonly MicDevice BuiltIn = new("built-in", "Built-in microphone", true);
    private static readonly MicDevice Headset = new("headset", "USB headset", false);

    private sealed class Backend : IMicBackend
    {
        private readonly object _lock = new();
        private List<MicDevice> _devices = [BuiltIn, Headset];
        private readonly ConcurrentQueue<EnumerationGate> _gates = new();
        private readonly ConcurrentQueue<EnumerationGate> _openGates = new();
        public readonly List<Stream> Streams = [];
        public event Action<bool>? DevicesChanged;
        public int Starts;
        public int Disposals;
        public bool FailNextStart;

        public void Start() => Starts++;

        public List<MicDevice> ListDevices()
        {
            if (_gates.TryDequeue(out var gate))
                gate.Wait();
            lock (_lock)
                return [.. _devices];
        }

        public IMicStream Open(string deviceId)
        {
            var stream = new Stream(deviceId) { FailOnStart = FailNextStart };
            FailNextStart = false;
            Streams.Add(stream);
            if (_openGates.TryDequeue(out var gate))
                gate.Wait();
            return stream;
        }

        public void SetDevices(params MicDevice[] devices)
        {
            lock (_lock)
                _devices = [.. devices];
        }

        public void Notify(bool defaultChanged = false) => DevicesChanged?.Invoke(defaultChanged);

        public EnumerationGate BlockNextEnumeration()
        {
            var gate = new EnumerationGate();
            _gates.Enqueue(gate);
            return gate;
        }

        public EnumerationGate BlockNextOpen()
        {
            var gate = new EnumerationGate();
            _openGates.Enqueue(gate);
            return gate;
        }

        public void Dispose() => Disposals++;
    }

    private sealed class Stream(string deviceId) : IMicStream
    {
        public string DeviceId { get; } = deviceId;
        public WaveFormat Format { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);
        public bool Running { get; private set; }
        public int Starts;
        public int Disposals;
        public bool FailOnStart;
        public event Action<byte[], int>? Data;
        public event Action<Exception>? Failed;

        public void Start()
        {
            Assert.Equal(0, Disposals);
            Starts++;
            if (FailOnStart)
                throw new IOException("The test driver could not start capture.");
            Running = true;
        }

        public void Fail()
        {
            Running = false;
            Failed?.Invoke(new IOException("The test microphone was disconnected."));
        }

        public void Push(float sample)
        {
            byte[] buffer = BitConverter.GetBytes(sample);
            Data?.Invoke(buffer, buffer.Length);
        }

        public void Dispose()
        {
            Running = false;
            Disposals++;
        }
    }

    private sealed class EnumerationGate : IDisposable
    {
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _release = new();

        public void Wait()
        {
            _entered.Set();
            if (!_release.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("The test did not release the microphone operation.");
        }

        public void WaitUntilEntered() => Assert.True(_entered.Wait(TimeSpan.FromSeconds(5)), "The microphone operation did not reach the test gate.");
        public void Release() => _release.Set();

        public void Dispose()
        {
            _release.Set();
        }
    }

    [Fact]
    public void StartupAndIdleDeviceUpdatesNeverOpenACaptureClient()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();
        Assert.Equal(1, backend.Starts);
        Assert.Equal(BuiltIn.Name, mic.DeviceName);
        Assert.Empty(backend.Streams);

        mic.SetPriority(["headset"]);
        mic.Synchronize();
        Assert.Equal(Headset.Name, mic.DeviceName);
        Assert.Empty(backend.Streams);

        mic.Reopen();
        mic.Synchronize();
        Assert.Empty(backend.Streams);

        backend.SetDevices(BuiltIn);
        backend.Notify();
        mic.Synchronize();
        Assert.Equal(BuiltIn.Name, mic.DeviceName);
        Assert.Empty(backend.Streams);
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void DefaultDeviceChangesDuringIdleOnlyUpdateTheDeviceName()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();

        backend.SetDevices(BuiltIn with { IsDefault = false }, Headset with { IsDefault = true });
        backend.Notify(defaultChanged: true);
        mic.Synchronize();

        Assert.Equal(Headset.Name, mic.DeviceName);
        Assert.Empty(backend.Streams);
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void OnlyTheLastLeaseReleaseDisposesTheCaptureClient()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();

        using var first = mic.Acquire();
        mic.Synchronize();
        var stream = Assert.Single(backend.Streams);
        Assert.Equal(1, stream.Starts);
        Assert.True(mic.IsCapturing);

        using var second = mic.Acquire();
        mic.Synchronize();
        Assert.Single(backend.Streams);
        Assert.Equal(1, stream.Starts);

        first.Dispose();
        mic.Synchronize();
        Assert.True(stream.Running);
        Assert.Equal(0, stream.Disposals);

        second.Dispose();
        mic.Synchronize();
        Assert.Equal(1, stream.Disposals);
        Assert.False(mic.IsCapturing);

        second.Dispose();
        mic.Synchronize();
        Assert.Equal(1, stream.Disposals);

        using var next = mic.Acquire();
        mic.Synchronize();
        Assert.Equal(2, backend.Streams.Count);
        Assert.NotSame(stream, backend.Streams[1]);
        Assert.Equal(1, backend.Streams[1].Starts);
        Assert.True(mic.IsCapturing);
    }

    [Fact]
    public void ChangingTheDeviceDuringRecordingDisposesAndReplacesItsClient()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();
        using var lease = mic.Acquire();
        mic.Synchronize();
        var previous = Assert.Single(backend.Streams);
        Assert.Equal(BuiltIn.Id, previous.DeviceId);

        mic.SetPriority(["headset"]);
        mic.Synchronize();

        Assert.Equal(1, previous.Disposals);
        Assert.Equal(2, backend.Streams.Count);
        var current = backend.Streams[1];
        Assert.Equal(Headset.Id, current.DeviceId);
        Assert.True(current.Running);

        lease.Dispose();
        mic.Synchronize();
        Assert.Equal(1, current.Disposals);
        Assert.False(mic.IsCapturing);

        backend.SetDevices(BuiltIn);
        backend.Notify();
        mic.Synchronize();
        Assert.Equal(BuiltIn.Name, mic.DeviceName);
        Assert.Equal(2, backend.Streams.Count);
    }

    [Fact]
    public void AnAbsentMicrophoneCanReturnWithoutOpeningItWhileIdle()
    {
        var backend = new Backend();
        backend.SetDevices();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();
        Assert.Equal("", mic.DeviceName);
        Assert.Empty(backend.Streams);

        backend.SetDevices(BuiltIn);
        backend.Notify();
        mic.Synchronize();
        Assert.Equal(BuiltIn.Name, mic.DeviceName);
        Assert.Empty(backend.Streams);

        using var lease = mic.Acquire();
        mic.Synchronize();
        Assert.True(Assert.Single(backend.Streams).Running);
    }

    [Fact]
    public void ACancelledQueuedAcquireNeverOpensTheMicrophone()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();

        using var gate = backend.BlockNextEnumeration();
        mic.Reopen();
        gate.WaitUntilEntered();
        var lease = mic.Acquire();
        lease.Dispose();
        gate.Release();
        mic.Synchronize();

        Assert.Empty(backend.Streams);
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void CancellingWhileTheDriverIsOpeningDisposesItsClientWithoutStartingCapture()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();

        using var gate = backend.BlockNextOpen();
        var lease = mic.Acquire();
        gate.WaitUntilEntered();
        lease.Dispose();
        gate.Release();
        mic.Synchronize();

        var stream = Assert.Single(backend.Streams);
        Assert.Equal(0, stream.Starts);
        Assert.Equal(1, stream.Disposals);
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void AClientWhoseStartFailsIsDisposedAndTheNextRecordingCanRetry()
    {
        var backend = new Backend { FailNextStart = true };
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();
        using var failedLease = mic.Acquire();
        mic.Synchronize();
        var failed = Assert.Single(backend.Streams);
        Assert.Equal(1, failed.Starts);
        Assert.Equal(1, failed.Disposals);
        Assert.False(mic.IsCapturing);

        failedLease.Dispose();
        mic.Synchronize();
        using var nextLease = mic.Acquire();
        mic.Synchronize();

        Assert.Equal(2, backend.Streams.Count);
        Assert.True(backend.Streams[1].Running);
        Assert.Equal(1, failed.Disposals);
    }

    [Fact]
    public void AFaultQueuedBeforeTheLastReleaseDoesNotReopenAnIdleMicrophone()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();
        using var lease = mic.Acquire();
        mic.Synchronize();
        var stream = Assert.Single(backend.Streams);

        using var gate = backend.BlockNextEnumeration();
        backend.Notify();
        gate.WaitUntilEntered();
        stream.Fail();
        lease.Dispose();
        gate.Release();
        mic.Synchronize();

        Assert.Single(backend.Streams);
        Assert.Equal(1, stream.Disposals);
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void AFaultDuringRecordingReleasesTheFailedClientBeforeRecovering()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();
        using var lease = mic.Acquire();
        mic.Synchronize();
        var previous = Assert.Single(backend.Streams);

        previous.Fail();
        mic.Synchronize();

        Assert.Equal(1, previous.Disposals);
        Assert.Equal(2, backend.Streams.Count);
        Assert.True(backend.Streams[1].Running);
        lease.Dispose();
        mic.Synchronize();
        Assert.Equal(1, backend.Streams[1].Disposals);
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void ReleasingTheClientStopsDeliveringItsAudioBlocks()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        int blocks = 0;
        mic.Block += (_, channels) =>
        {
            Assert.Equal(1, channels);
            blocks++;
        };
        mic.Start([]);
        mic.Synchronize();
        using var lease = mic.Acquire();
        mic.Synchronize();
        var stream = Assert.Single(backend.Streams);
        stream.Push(0.25f);
        Assert.Equal(1, blocks);

        lease.Dispose();
        mic.Synchronize();
        stream.Push(0.5f);

        Assert.Equal(1, blocks);
        Assert.Equal(1, stream.Disposals);
    }

    [Fact]
    public void ReconnectingDuringRecordingOpensANewClientOnlyWhileStillLeased()
    {
        var backend = new Backend();
        using var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();
        using var lease = mic.Acquire();
        mic.Synchronize();
        var previous = Assert.Single(backend.Streams);

        backend.SetDevices();
        backend.Notify();
        mic.Synchronize();
        Assert.Equal(1, previous.Disposals);
        Assert.False(mic.IsCapturing);
        Assert.Equal("", mic.DeviceName);

        backend.SetDevices(BuiltIn);
        backend.Notify();
        mic.Synchronize();
        Assert.Equal(2, backend.Streams.Count);
        Assert.True(backend.Streams[1].Running);

        lease.Dispose();
        mic.Synchronize();
        Assert.Equal(1, backend.Streams[1].Disposals);

        backend.Notify(defaultChanged: true);
        mic.Synchronize();
        Assert.Equal(2, backend.Streams.Count);
        Assert.False(mic.IsCapturing);
    }

    [Fact]
    public void DisposingTheMicrophoneReleasesItsActiveClientAndBackend()
    {
        var backend = new Backend();
        var mic = new MicCapture(() => backend);
        mic.Start([]);
        mic.Synchronize();
        using var lease = mic.Acquire();
        mic.Synchronize();
        var stream = Assert.Single(backend.Streams);

        mic.Dispose();
        mic.Dispose();

        Assert.Equal(1, stream.Disposals);
        Assert.Equal(1, backend.Disposals);
        Assert.False(stream.Running);
        Assert.False(mic.IsCapturing);
    }
}
