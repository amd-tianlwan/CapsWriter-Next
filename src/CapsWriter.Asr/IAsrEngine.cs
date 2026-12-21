namespace CapsWriter.Asr;

/// <summary>One serialized recognition backend; implementations own every native object they create.</summary>
public interface IAsrEngine : IDisposable
{
    DateTime LastUsedUtc { get; }
    AsrEngineInfo Info { get; }
    SegmentResult DecodeSegment(ReadOnlySpan<float> audio, string? context, string? language, CancellationToken cancel = default);
    void Warmup();
}

/// <summary>Only remote engines may interrupt from another thread; native engines remain worker-owned.</summary>
public interface IInterruptibleAsrEngine { void Interrupt(); }

public sealed record AsrEngineInfo(bool DirectML, bool GpuDecoder, string Backend);

public sealed class AsrInputException(string message) : ArgumentException(message);

/// <summary>A worker could not be stopped; starting another model would overlap native resources.</summary>
public sealed class AsrTeardownException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class AsrInferenceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Checks native-call bounds before allocating buffers or submitting a batch.</summary>
public static class DecodeLimits
{
    public static int GenerationBudget(int promptTokens, int contextSize, int batchSize, int embeddingSize, int embeddingValues)
    {
        if (promptTokens <= 0 || contextSize <= 0 || batchSize <= 0 || embeddingSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(promptTokens));
        if ((long)promptTokens * embeddingSize != embeddingValues)
            throw new ArgumentException("语音嵌入维度不匹配");
        if (promptTokens > batchSize || (long)promptTokens + QwenDecoderTokens > contextSize)
            throw new AsrInputException("识别提示词超出模型上下文限制");
        return QwenDecoderTokens;
    }

    public const int QwenDecoderTokens = 512;
}
