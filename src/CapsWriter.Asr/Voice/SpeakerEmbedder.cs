using Microsoft.ML.OnnxRuntime;

namespace CapsWriter.Asr.Voice;

/// <summary>A voice embedding of a stretch of 16 kHz speech; unit length, so the dot product of two is their cosine.</summary>
public interface ISpeakerEmbedder
{
    /// <summary>Null when the audio is shorter than <see cref="SpeakerEmbedder.MinSeconds"/>.</summary>
    float[]? Embed(ReadOnlySpan<float> audio);
}

/// <summary>
/// 3D-Speaker CAM++ (zh-en, 192 dimensions) on the CPU: Kaldi filterbank features with their mean over the clip
/// removed, as the Sherpa ONNX extractor of the evaluation feeds it. Calls may come from several threads.
/// </summary>
public sealed class SpeakerEmbedder : ISpeakerEmbedder, IDisposable
{
    public const string ModelFile = "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx";

    /// <summary>Shorter audio gives no usable embedding.</summary>
    public const double MinSeconds = 0.6;

    private readonly InferenceSession _session;
    private readonly RunOptions _runOptions = new();
    private readonly KaldiFbank _fbank = new();
    private readonly string _input, _output;

    public int Dimensions { get; }

    public SpeakerEmbedder(string modelPath, int threads = 2)
    {
        using var options = new SessionOptions
        {
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = threads,
            InterOpNumThreads = 1,
        };
        // The recognizer needs the cores while this waits for the next stretch of speech.
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        _session = new InferenceSession(modelPath, options);
        _input = _session.InputNames[0];
        _output = _session.OutputNames[0];
        Dimensions = (int)_session.OutputMetadata[_output].Dimensions[^1];
    }

    public float[]? Embed(ReadOnlySpan<float> audio)
    {
        if (audio.Length < MinSeconds * SegmentBuffer.SampleRate) return null;
        var features = _fbank.Compute(audio, out int frames);
        for (int bin = 0; bin < KaldiFbank.Bins; bin++)
        {
            double mean = 0;
            for (int f = 0; f < frames; f++) mean += features[f * KaldiFbank.Bins + bin];
            mean /= frames;
            for (int f = 0; f < frames; f++) features[f * KaldiFbank.Bins + bin] -= (float)mean;
        }
        using var value = OrtValue.CreateTensorValueFromMemory(features, [1, frames, KaldiFbank.Bins]);
        using var outputs = _session.Run(_runOptions, [_input], [value], [_output]);
        var vector = outputs[0].GetTensorDataAsSpan<float>().ToArray();
        return Normalize(vector);
    }

    public static float[] Normalize(float[] vector)
    {
        double norm = 0;
        foreach (float v in vector) norm += v * (double)v;
        norm = Math.Sqrt(norm) + 1e-9;
        for (int i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
        return vector;
    }

    public static float Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i++) sum += a[i] * (double)b[i];
        return (float)sum;
    }

    public void Dispose()
    {
        _session.Dispose();
        _runOptions.Dispose();
    }
}
