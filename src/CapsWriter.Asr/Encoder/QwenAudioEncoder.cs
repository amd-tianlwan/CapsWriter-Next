using System.Diagnostics;
using CapsWriter.Asr.Audio;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace CapsWriter.Asr.Encoder;

/// <summary>
/// Qwen3-ASR audio encoder split into two ONNX models, as exported for CapsWriter-Offline:
/// the frontend turns each 100-frame mel chunk into 13 frames, the backend is the transformer.
/// </summary>
public sealed class QwenAudioEncoder : IDisposable
{
    private const int MelChunk = 100;
    private const int FramesPerChunk = 13;

    private readonly InferenceSession _frontend;
    private readonly InferenceSession _backend;
    private readonly RunOptions _runOptions = new();
    private readonly MelExtractor _mel = new();
    private readonly bool _fp16;
    private readonly int _padFrames;
    private readonly string _frontendInput;
    private readonly string _backendHidden = "hidden_states";
    private readonly string _backendMask = "attention_mask";
    private bool _disposed;

    public bool UsesDirectML { get; }
    public int OutputDim { get; }
    public string? FallbackReason { get; }

    public QwenAudioEncoder(string frontendPath, string backendPath, bool useDirectML, int dmlPadSeconds = 30, Action<string>? log = null, bool allowCpuFallback = true)
    {
        if (dmlPadSeconds is < 1 or > 80) throw new ArgumentOutOfRangeException(nameof(dmlPadSeconds));
        InferenceSession? frontend = null, backend = null;
        try
        {
            if (useDirectML)
            {
                try
                {
                    frontend = CreateSession(frontendPath, directML: true);
                    backend = CreateSession(backendPath, directML: true);
                    UsesDirectML = true;
                }
                catch (Exception ex) when (allowCpuFallback)
                {
                    FallbackReason = ex.Message;
                    log?.Invoke($"DirectML is unavailable for the audio encoder, using CPU: {ex.Message}");
                    frontend?.Dispose();
                    frontend = null;
                }
            }

            _frontend = frontend ??= CreateSession(frontendPath, directML: false);
            _backend = backend ??= CreateSession(backendPath, directML: false);

            _frontendInput = _frontend.InputNames[0];
            _fp16 = _frontend.InputMetadata[_frontendInput].ElementDataType == TensorElementType.Float16;
            OutputDim = (int)_backend.OutputMetadata[_backend.OutputNames[0]].Dimensions[^1];
            _padFrames = dmlPadSeconds * FramesPerChunk;

            // Warm up: DirectML compiles kernels for the padded 30 s shape, CPU only needs a short clip.
            var warmup = new float[MelExtractor.SampleRate * (UsesDirectML ? dmlPadSeconds : 2)];
            Encode(warmup, out _);
        }
        catch
        {
            frontend?.Dispose();
            backend?.Dispose();
            _runOptions.Dispose();
            throw;
        }
    }

    private static InferenceSession CreateSession(string path, bool directML)
    {
        var options = new SessionOptions
        {
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        options.AddSessionConfigEntry("session.inter_op.allow_spinning", "0");
        if (directML)
        {
            // Required by the DirectML execution provider.
            options.EnableMemoryPattern = false;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.AppendExecutionProvider_DML(0);
        }
        try
        {
            return new InferenceSession(path, options);
        }
        finally
        {
            options.Dispose();
        }
    }

    /// <summary>Encodes 16 kHz mono audio into audio embeddings, row-major [frames, OutputDim].</summary>
    public float[] Encode(ReadOnlySpan<float> audio, out int frames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (audio.Length > 80 * MelExtractor.SampleRate) throw new ArgumentOutOfRangeException(nameof(audio));
        var mel = _mel.Compute(audio, out int melFrames);
        var hidden = RunFrontend(mel, melFrames, out int seqLen, out int hiddenDim);
        var embd = RunBackend(hidden, seqLen, hiddenDim);
        frames = seqLen;
        return embd;
    }

    /// <summary>Encoder output length for <paramref name="melFrames"/> mel frames (Python floor division).</summary>
    public static int OutputLength(int melFrames)
    {
        int leave = melFrames % 100;
        int feat = FloorDiv(leave - 1, 2) + 1;
        return FloorDiv(FloorDiv(feat - 1, 2) + 1 - 1, 2) + 1 + melFrames / 100 * FramesPerChunk;
    }

    private static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);

    private ushort[] RunFrontend(double[] mel, int melFrames, out int seqLen, out int hiddenDim)
    {
        int padded = (melFrames + MelChunk - 1) / MelChunk * MelChunk;
        int chunks = padded / MelChunk;
        hiddenDim = 0;
        ushort[]? all = null;

        var input = new float[MelExtractor.NMels * MelChunk];
        var input16 = new Float16[input.Length];
        for (int c = 0; c < chunks; c++)
        {
            for (int m = 0; m < MelExtractor.NMels; m++)
            {
                for (int t = 0; t < MelChunk; t++)
                {
                    int frame = c * MelChunk + t;
                    // Padding frames are 0 in the normalized domain.
                    double v = frame < melFrames ? mel[m * melFrames + frame] : 0.0;
                    if (_fp16)
                        input16[m * MelChunk + t] = ToFloat16(v);
                    else
                        input[m * MelChunk + t] = (float)v;
                }
            }

            using var value = _fp16
                ? OrtValue.CreateTensorValueFromMemory(input16, [1, MelExtractor.NMels, MelChunk])
                : OrtValue.CreateTensorValueFromMemory(input, [1, MelExtractor.NMels, MelChunk]);
            using var outputs = _frontend.Run(_runOptions, [_frontendInput], [value], [_frontend.OutputNames[0]]);
            var shape = outputs[0].GetTensorTypeAndShape().Shape;
            hiddenDim = (int)shape[^1];
            int rows = (int)shape[1];
            all ??= new ushort[chunks * rows * hiddenDim];
            CopyAsFloat16Bits(outputs[0], all.AsSpan(c * rows * hiddenDim, rows * hiddenDim));
        }

        seqLen = OutputLength(melFrames);
        return all!.AsSpan(0, seqLen * hiddenDim).ToArray();
    }

    private float[] RunBackend(ushort[] hidden, int seqLen, int hiddenDim)
    {
        int time = UsesDirectML && seqLen < _padFrames ? _padFrames : seqLen;
        var mask = new Float16[time * time];
        if (time > seqLen)
        {
            var masked = ToFloat16(-10000.0);
            for (int q = 0; q < time; q++)
                for (int k = seqLen; k < time; k++)
                    mask[q * time + k] = masked;
        }

        using var hiddenValue = CreateHidden(hidden, seqLen, time, hiddenDim);
        using var maskValue = _fp16
            ? OrtValue.CreateTensorValueFromMemory(mask, [1, 1, time, time])
            : OrtValue.CreateTensorValueFromMemory(Array.ConvertAll(mask, h => (float)BitConverter.UInt16BitsToHalf(h.value)), [1, 1, time, time]);
        using var outputs = _backend.Run(_runOptions, [_backendHidden, _backendMask], [hiddenValue, maskValue], [_backend.OutputNames[0]]);

        var result = new float[seqLen * OutputDim];
        if (_fp16)
        {
            var span = outputs[0].GetTensorDataAsSpan<Float16>();
            for (int i = 0; i < result.Length; i++)
                result[i] = (float)BitConverter.UInt16BitsToHalf(span[i].value);
        }
        else
        {
            outputs[0].GetTensorDataAsSpan<float>()[..result.Length].CopyTo(result);
        }
        return result;
    }

    private OrtValue CreateHidden(ushort[] hidden, int seqLen, int time, int hiddenDim)
    {
        if (_fp16)
        {
            var data = new Float16[time * hiddenDim];
            for (int i = 0; i < seqLen * hiddenDim; i++)
                data[i] = new Float16(hidden[i]);
            return OrtValue.CreateTensorValueFromMemory(data, [1, time, hiddenDim]);
        }
        var f = new float[time * hiddenDim];
        for (int i = 0; i < seqLen * hiddenDim; i++)
            f[i] = (float)BitConverter.UInt16BitsToHalf(hidden[i]);
        return OrtValue.CreateTensorValueFromMemory(f, [1, time, hiddenDim]);
    }

    private void CopyAsFloat16Bits(OrtValue value, Span<ushort> destination)
    {
        if (_fp16)
        {
            var span = value.GetTensorDataAsSpan<Float16>();
            for (int i = 0; i < destination.Length; i++)
                destination[i] = span[i].value;
        }
        else
        {
            var span = value.GetTensorDataAsSpan<float>();
            for (int i = 0; i < destination.Length; i++)
                destination[i] = BitConverter.HalfToUInt16Bits((Half)span[i]);
        }
    }

    // numpy astype(float16) rounds float64 straight to half (round to nearest even).
    private static Float16 ToFloat16(double v) => new(BitConverter.HalfToUInt16Bits((Half)v));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _frontend.Dispose();
        _backend.Dispose();
        _runOptions.Dispose();
    }
}
