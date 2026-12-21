using System.Diagnostics;
using System.Runtime.CompilerServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace CapsWriter.Platform.Audio;

/// <summary>
/// Decodes audio or video files to 16 kHz mono float. Uses ffmpeg when it is installed (what the old app used, so
/// transcripts match it exactly) and Media Foundation otherwise.
/// </summary>
public static class AudioDecoder
{
    public const int SampleRate = 16000;
    private const int ChunkSamples = SampleRate * 10;

    public static string? FindFfmpeg()
    {
        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe") };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim('"'), "ffmpeg.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>Total duration in seconds, or 0 when unknown.</summary>
    public static double Duration(string path)
    {
        try
        {
            using var reader = new MediaFoundationReader(path);
            return reader.TotalTime.TotalSeconds;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static IAsyncEnumerable<float[]> DecodeAsync(string path, CancellationToken ct = default) =>
        FindFfmpeg() is { } ffmpeg ? DecodeWithFfmpegAsync(ffmpeg, path, ct) : DecodeWithMediaFoundationAsync(path, ct);

    private static async IAsyncEnumerable<float[]> DecodeWithFfmpegAsync(string ffmpeg, string path, [EnumeratorCancellation] CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-v", "error", "-nostdin", "-i", path, "-f", "f32le", "-ac", "1", "-ar", "16000", "-" })
            psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg could not start");
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var stream = process.StandardOutput.BaseStream;
        var buffer = new byte[ChunkSamples * 4];
        try
        {
            while (true)
            {
                int filled = 0;
                while (filled < buffer.Length)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
                    if (n == 0)
                        break;
                    filled += n;
                }
                int samples = filled / 4;
                if (samples > 0)
                {
                    var chunk = new float[samples];
                    Buffer.BlockCopy(buffer, 0, chunk, 0, samples * 4);
                    yield return chunk;
                }
                if (filled < buffer.Length)
                    break;
            }
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"ffmpeg could not decode the file: {(await stderr.ConfigureAwait(false)).Trim()}");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
    }

    private static async IAsyncEnumerable<float[]> DecodeWithMediaFoundationAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new MediaFoundationReader(path);
        ISampleProvider source = reader.ToSampleProvider();
        if (source.WaveFormat.Channels > 1)
            source = new Downmix(source);
        if (source.WaveFormat.SampleRate != SampleRate)
            source = new WdlResamplingSampleProvider(source, SampleRate);
        var buffer = new float[ChunkSamples];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int n = source.Read(buffer, 0, buffer.Length);
            if (n <= 0)
                break;
            yield return buffer[..n];
            await Task.Yield();
        }
    }

    /// <summary>Averages all channels into one.</summary>
    private sealed class Downmix(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private float[] _buffer = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            int needed = count * _channels;
            if (_buffer.Length < needed)
                _buffer = new float[needed];
            int read = source.Read(_buffer, 0, needed);
            int frames = read / _channels;
            for (int f = 0; f < frames; f++)
            {
                float sum = 0;
                for (int c = 0; c < _channels; c++)
                    sum += _buffer[f * _channels + c];
                buffer[offset + f] = sum / _channels;
            }
            return frames;
        }
    }
}
