using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Dsp;
using NAudio.Wave;

namespace CapsWriter.Platform.Audio;

public sealed record MicDevice(string Id, string Name, bool IsDefault);

internal interface IMicBackend : IDisposable
{
    event Action<bool>? DevicesChanged;
    List<MicDevice> ListDevices();
    void Start();
    IMicStream Open(string deviceId);
}

internal interface IMicStream : IDisposable
{
    WaveFormat Format { get; }
    bool Running { get; }
    event Action<byte[], int>? Data;
    event Action<Exception>? Failed;
    void Start();
}

/// <summary>Interleaved 48 kHz audio blocks (the microphone, or a file in tests).</summary>
public interface IAudioSource
{
    event Action<float[], int>? Block;

    /// <summary>Starts delivering audio until the returned lease is disposed (leases nest).</summary>
    IDisposable Acquire();
}

/// <summary>
/// The microphone, opened only while a recording (or an explicitly started level meter) holds a lease. Idle device
/// discovery reads endpoint metadata without activating an audio client. Delivers 48 kHz float blocks with one or
/// two channels; picks the first device whose name contains a preferred fragment, otherwise the system default.
/// </summary>
public sealed class MicCapture : IAudioSource, IDisposable
{
    public const int SampleRate = 48000;

    private readonly BlockingCollection<Action> _control = new();
    private readonly Thread _controlThread;
    private readonly IMicBackend _backend;
    private IMicStream? _stream;
    private BlockConverter? _converter;
    private string? _deviceId;
    private bool _usingDefault;
    private List<string> _priority = [];
    private int _leases;
    private bool _started;
    private volatile bool _disposed;

    /// <summary>Interleaved 48 kHz samples and the channel count (1 or 2). Raised on the capture thread while leased.</summary>
    public event Action<float[], int>? Block;

    /// <summary>Raised with the selected device name, or an empty string when no microphone is available; does not imply capture.</summary>
    public event Action<string>? DeviceOpened;

    public string DeviceName { get; private set; } = "";
    public bool IsCapturing => _stream?.Running == true;
    public Action<string>? Log { get; set; }

    public MicCapture() : this(() => new WasapiBackend()) { }

    internal MicCapture(Func<IMicBackend> createBackend)
    {
        _controlThread = new Thread(() =>
        {
            foreach (var action in _control.GetConsumingEnumerable())
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    Log?.Invoke($"Microphone control failed: {ex.Message}");
                }
            }
        })
        { IsBackground = true, Name = "mic-control" };
        _controlThread.SetApartmentState(ApartmentState.MTA);
        _controlThread.Start();
        _backend = Invoke(createBackend);
        _backend.DevicesChanged += OnDevicesChanged;
    }

    private void Post(Action action)
    {
        if (_disposed)
            return;
        try { _control.Add(action); }
        catch (InvalidOperationException) when (_disposed) { }
    }

    private T Invoke<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>();
        _control.Add(() =>
        {
            try
            {
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task.GetAwaiter().GetResult();
    }

    internal void Synchronize() => Invoke(() => true);

    public static List<MicDevice> ListDevices()
    {
        using var backend = new WasapiBackend();
        return backend.ListDevices();
    }

    /// <summary>Watches and selects devices using metadata only; the audio client is opened by <see cref="Acquire"/>.</summary>
    public void Start(IEnumerable<string> priority)
    {
        var list = priority.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        Post(() =>
        {
            _priority = list;
            if (!_started)
            {
                try { _backend.Start(); }
                catch (COMException ex) { Log?.Invoke($"Device notifications unavailable: {ex.Message}"); }
                _started = true;
            }
            RefreshDevice();
        });
    }

    public void SetPriority(IEnumerable<string> priority)
    {
        var list = priority.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        Post(() =>
        {
            if (list.SequenceEqual(_priority))
                return;
            _priority = list;
            RefreshDevice();
        });
    }

    /// <summary>Refreshes the device after a driver hiccup; opens a new stream only if still leased.</summary>
    public void Reopen() => Post(RefreshDevice);

    public IDisposable Acquire()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.Increment(ref _leases) == 1)
            Post(StartIfLeased);
        return new Lease(this);
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _leases) == 0)
            Post(StopIfIdle);
    }

    private sealed class Lease(MicCapture owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release();
        }
    }

    private void StartIfLeased()
    {
        if (_disposed || Volatile.Read(ref _leases) <= 0 || _stream?.Running == true)
            return;
        RefreshDevice();
    }

    private void OpenIfLeased()
    {
        if (_disposed || Volatile.Read(ref _leases) <= 0 || _deviceId is null)
            return;
        try
        {
            var stream = _backend.Open(_deviceId);
            _stream = stream;
            // A key release may arrive while the driver is opening. Never leave its client open without a lease.
            if (_disposed || Volatile.Read(ref _leases) <= 0)
            {
                CloseStream();
                return;
            }
            _converter = new BlockConverter(stream.Format);
            stream.Data += OnData;
            stream.Failed += OnFailed;
            stream.Start();
            Log?.Invoke($"Microphone opened: {DeviceName} ({stream.Format.SampleRate} Hz, {stream.Format.Channels} ch, {stream.Format.Encoding})");
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Opening microphone {DeviceName} failed: {ex.Message}");
            CloseStream();
            DeviceName = "";
        }
    }

    private void StopIfIdle()
    {
        if (Volatile.Read(ref _leases) == 0)
            CloseStream();
    }

    private MicDevice? Pick(out bool isDefault)
    {
        isDefault = false;
        var devices = _backend.ListDevices();
        foreach (var fragment in _priority)
        {
            var match = devices.FirstOrDefault(d => d.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }
        if (_priority.Count > 0 && devices.Count > 0)
            Log?.Invoke($"No microphone matches [{string.Join(", ", _priority)}]; using the system default. Available: {string.Join("; ", devices.Select(d => d.Name))}");
        isDefault = true;
        return devices.FirstOrDefault(d => d.IsDefault);
    }

    /// <summary>Refreshes endpoint metadata; creates an audio client only for an active lease.</summary>
    private void RefreshDevice()
    {
        if (_disposed)
            return;
        CloseStream();
        MicDevice? device;
        try
        {
            device = Pick(out _usingDefault);
        }
        catch (COMException ex)
        {
            Log?.Invoke($"Listing microphones failed: {ex.Message}");
            device = null;
        }
        if (device is null)
        {
            Log?.Invoke("No microphone: Windows has no active recording device");
            // A later endpoint notification will select a device without opening it while idle.
            _deviceId = null;
            DeviceName = "";
            DeviceOpened?.Invoke("");
            return;
        }
        _deviceId = device.Id;
        DeviceName = device.Name;
        OpenIfLeased();
        DeviceOpened?.Invoke(DeviceName);
    }

    private void OnData(byte[] buffer, int bytes)
    {
        var converter = _converter;
        if (converter is null || bytes == 0 || Volatile.Read(ref _leases) <= 0)
            return;
        var (samples, channels) = converter.Convert(buffer, bytes);
        if (samples.Length > 0)
            Block?.Invoke(samples, channels);
    }

    private void OnFailed(Exception ex)
    {
        Log?.Invoke($"Microphone stopped: {ex.Message}; refreshing the device");
        Post(RefreshDevice);
    }

    private void CloseStream()
    {
        var stream = _stream;
        _stream = null;
        _converter = null;
        if (stream is null)
            return;
        stream.Data -= OnData;
        stream.Failed -= OnFailed;
        stream.Dispose();
    }

    private void OnDevicesChanged(bool defaultChanged)
    {
        Post(() =>
        {
            if (_disposed)
                return;
            if (defaultChanged && _usingDefault)
            {
                RefreshDevice();
                return;
            }
            try
            {
                if (Pick(out _)?.Id != _deviceId)
                    RefreshDevice();
            }
            catch (COMException)
            {
                RefreshDevice();
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Post(() =>
        {
            _backend.DevicesChanged -= OnDevicesChanged;
            CloseStream();
            _backend.Dispose();
        });
        _disposed = true;
        _control.CompleteAdding();
        _controlThread.Join(TimeSpan.FromSeconds(2));
    }

    private sealed class WasapiBackend : IMicBackend
    {
        private readonly MMDeviceEnumerator _enumerator = new();
        private readonly Notifications _notifications;
        private bool _watching;

        public event Action<bool>? DevicesChanged;

        public WasapiBackend() => _notifications = new Notifications(this);

        public List<MicDevice> ListDevices()
        {
            string? defaultId = null;
            try
            {
                using var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
                defaultId = device.ID;
            }
            catch (COMException) { }
            var devices = new List<MicDevice>();
            foreach (var device in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                    devices.Add(new MicDevice(device.ID, device.FriendlyName, device.ID == defaultId));
            }
            return devices;
        }

        public void Start()
        {
            _enumerator.RegisterEndpointNotificationCallback(_notifications);
            _watching = true;
        }

        public IMicStream Open(string deviceId)
        {
            using var device = _enumerator.GetDevice(deviceId);
            return new WasapiStream(device);
        }

        public void Dispose()
        {
            if (_watching)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_notifications); }
                catch (COMException) { }
            }
            _enumerator.Dispose();
        }

        private sealed class Notifications(WasapiBackend owner) : IMMNotificationClient
        {
            public void OnDeviceStateChanged(string deviceId, DeviceState newState) => owner.DevicesChanged?.Invoke(false);
            public void OnDeviceAdded(string pwstrDeviceId) => owner.DevicesChanged?.Invoke(false);
            public void OnDeviceRemoved(string deviceId) => owner.DevicesChanged?.Invoke(false);

            public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
            {
                if (flow == DataFlow.Capture && role == Role.Console)
                    owner.DevicesChanged?.Invoke(true);
            }

            public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
            {
            }
        }
    }

    /// <summary>
    /// A shared-mode WASAPI capture stream whose native clients live only for the duration of a lease.
    /// </summary>
    private sealed class WasapiStream : IMicStream
    {
        private const long BufferDuration = 100 * 10000;

        private readonly AudioClient _client;
        private readonly AudioCaptureClient _capture;
        private readonly EventWaitHandle _ready = new(false, EventResetMode.AutoReset);
        private Thread? _thread;
        private volatile bool _running;
        private byte[] _buffer = [];

        public WaveFormat Format { get; }
        public bool Running => _running;
        public event Action<byte[], int>? Data;
        public event Action<Exception>? Failed;

        public WasapiStream(MMDevice device)
        {
            try
            {
                _client = device.AudioClient;
                Format = _client.MixFormat;
                _client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, BufferDuration, 0, Format, Guid.Empty);
                _client.SetEventHandle(_ready.SafeWaitHandle.DangerousGetHandle());
                _capture = _client.AudioCaptureClient;
            }
            catch
            {
                _client?.Dispose();
                _ready.Dispose();
                throw;
            }
        }

        public void Start()
        {
            if (_running)
                return;
            _client.Reset();
            _running = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "mic-capture", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            _client.Start();
        }

        private void Stop()
        {
            _running = false;
            _ready.Set();
            _thread?.Join(TimeSpan.FromSeconds(1));
            _thread = null;
            try
            {
                _client.Stop();
                _client.Reset();
            }
            catch (COMException)
            {
            }
        }

        private void Loop()
        {
            try
            {
                int blockAlign = Format.BlockAlign;
                while (_running)
                {
                    _ready.WaitOne(200);
                    int packet;
                    while (_running && (packet = _capture.GetNextPacketSize()) > 0)
                    {
                        var data = _capture.GetBuffer(out int frames, out var flags);
                        int bytes = frames * blockAlign;
                        if (_buffer.Length < bytes)
                            _buffer = new byte[bytes];
                        if ((flags & AudioClientBufferFlags.Silent) != 0)
                            Array.Clear(_buffer, 0, bytes);
                        else
                            Marshal.Copy(data, _buffer, 0, bytes);
                        _capture.ReleaseBuffer(frames);
                        if (bytes > 0)
                            Data?.Invoke(_buffer, bytes);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running)
                {
                    _running = false;
                    Failed?.Invoke(ex);
                }
            }
        }

        public void Dispose()
        {
            try { Stop(); }
            finally
            {
                try { _client.Dispose(); }
                finally { _ready.Dispose(); }
            }
        }
    }

    /// <summary>Device format → interleaved float at 48 kHz, keeping at most two channels.</summary>
    private sealed class BlockConverter
    {
        private static readonly Guid IeeeFloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");

        private readonly WaveFormat _format;
        private readonly bool _float;
        private readonly int _bytesPerSample, _inChannels, _outChannels;
        private readonly WdlResampler? _resampler;

        public BlockConverter(WaveFormat format)
        {
            _format = format;
            _float = format.Encoding == WaveFormatEncoding.IeeeFloat
                || (format is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubtype);
            _bytesPerSample = format.BitsPerSample / 8;
            _inChannels = Math.Max(1, format.Channels);
            _outChannels = Math.Min(2, _inChannels);
            if (format.SampleRate != SampleRate)
            {
                _resampler = new WdlResampler();
                _resampler.SetMode(true, 2, false);
                _resampler.SetFilterParms();
                _resampler.SetFeedMode(true);
                _resampler.SetRates(format.SampleRate, SampleRate);
            }
        }

        public (float[] Samples, int Channels) Convert(byte[] buffer, int bytes)
        {
            int frames = bytes / (_bytesPerSample * _inChannels);
            var output = new float[frames * _outChannels];
            for (int f = 0; f < frames; f++)
            {
                for (int c = 0; c < _outChannels; c++)
                    output[f * _outChannels + c] = Sample(buffer, (f * _inChannels + c) * _bytesPerSample);
            }
            if (_resampler is null)
                return (output, _outChannels);

            int needed = _resampler.ResamplePrepare(frames, _outChannels, out var inBuffer, out var inOffset);
            Array.Copy(output, 0, inBuffer, inOffset, Math.Min(needed, frames) * _outChannels);
            int maxOut = (int)((long)frames * SampleRate / _format.SampleRate) + 64;
            var resampled = new float[maxOut * _outChannels];
            int produced = _resampler.ResampleOut(resampled, 0, needed, maxOut, _outChannels);
            Array.Resize(ref resampled, produced * _outChannels);
            return (resampled, _outChannels);
        }

        private float Sample(byte[] b, int offset)
        {
            if (_float)
                return _bytesPerSample == 8 ? (float)BitConverter.ToDouble(b, offset) : BitConverter.ToSingle(b, offset);
            return _bytesPerSample switch
            {
                2 => BitConverter.ToInt16(b, offset) / 32768f,
                3 => ((b[offset] << 8) | (b[offset + 1] << 16) | (b[offset + 2] << 24)) / 2147483648f,
                4 => BitConverter.ToInt32(b, offset) / 2147483648f,
                _ => (b[offset] - 128) / 128f,
            };
        }
    }
}
