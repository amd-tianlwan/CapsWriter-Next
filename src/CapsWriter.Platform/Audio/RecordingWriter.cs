using CapsWriter.Core.Output;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace CapsWriter.Platform.Audio;

/// <summary>
/// One saved recording. Audio is written to a local temporary WAV while recording, encoded to a 192 kbps MP3
/// with Media Foundation when the recording ends, and moved to YYYY/MM/assets with the recognized text in its
/// name once the result is known (old AudioFileManager). Keeps the WAV if no MP3 encoder is available.
/// </summary>
public sealed class RecordingWriter
{
    private static readonly Lazy<bool> MediaFoundation = new(() =>
    {
        try
        {
            MediaFoundationApi.Startup();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    });

    private readonly string _baseDir;
    private readonly DateTime _start;
    private readonly string _tempWav;
    private readonly int _channels;
    private WaveFileWriter? _writer;
    private Task<string?>? _encoded;
    private short[] _pcm = [];

    public Action<string>? Log { get; set; }

    public RecordingWriter(string baseDir, string tempDir, DateTime start, int channels)
    {
        _baseDir = baseDir;
        _start = start;
        _channels = channels;
        Directory.CreateDirectory(tempDir);
        _tempWav = Path.Combine(tempDir, $"({start:yyyyMMdd-HHmmss}){Guid.NewGuid():N}.wav");
        _writer = new WaveFileWriter(_tempWav, new WaveFormat(MicCapture.SampleRate, 16, channels));
    }

    public int Channels => _channels;

    /// <summary>Appends interleaved samples with <see cref="Channels"/> channels.</summary>
    public void Write(ReadOnlySpan<float> interleaved)
    {
        if (_writer is null)
            return;
        if (_pcm.Length < interleaved.Length)
            _pcm = new short[interleaved.Length];
        for (int i = 0; i < interleaved.Length; i++)
            _pcm[i] = (short)Math.Clamp(interleaved[i] * 32767f, -32768f, 32767f);
        _writer.WriteSamples(_pcm, 0, interleaved.Length);
    }

    /// <summary>Closes the WAV and starts the MP3 encoding in the background.</summary>
    public void Complete()
    {
        if (_writer is null)
            return;
        _writer.Dispose();
        _writer = null;
        _encoded = Task.Run(Encode);
    }

    private string? Encode()
    {
        if (!MediaFoundation.Value)
            return _tempWav;
        var mp3 = Path.ChangeExtension(_tempWav, ".mp3");
        try
        {
            using (var reader = new WaveFileReader(_tempWav))
                MediaFoundationEncoder.EncodeToMp3(reader, mp3, 192000);
            File.Delete(_tempWav);
            return mp3;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"MP3 encoding failed, keeping WAV: {ex.Message}");
            TryDelete(mp3);
            return File.Exists(_tempWav) ? _tempWav : null;
        }
    }

    /// <summary>Moves the encoded file to YYYY/MM/assets/(YYYYMMDD-HHMMSS)text.mp3 and returns its path.</summary>
    public async Task<string?> SaveAsync(string text, int nameLength)
    {
        if (_encoded is null)
            Complete();
        var encoded = await _encoded!.ConfigureAwait(false);
        if (encoded is null || !File.Exists(encoded))
            return null;
        try
        {
            var folder = RecordingNames.Folder(_baseDir, _start);
            Directory.CreateDirectory(folder);
            var target = RecordingNames.Unique(folder, RecordingNames.Stem(_start, text, nameLength), Path.GetExtension(encoded));
            File.Move(encoded, target);
            return target;
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Saving the recording failed: {ex.Message}");
            return null;
        }
    }

    public void Discard()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception)
        {
        }
        _writer = null;
        var encoding = _encoded;
        if (encoding is null)
            TryDelete(_tempWav);
        else
            _ = encoding.ContinueWith(t => { if (t.Result is { } f) TryDelete(f); TryDelete(_tempWav); }, TaskScheduler.Default);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
        }
    }
}
