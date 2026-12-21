using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using CapsWriter.Asr.Native;

namespace CapsWriter.Asr.Decoder;

public sealed class DecodeResult
{
    public string Text { get; set; } = "";
    public bool Aborted { get; set; }
    public bool Failed { get; set; }
    public int NativeCode { get; set; }
    public int PrefillTokens { get; set; }
    public double PrefillSeconds { get; set; }
    public int GeneratedTokens { get; set; }
    public double GenerateSeconds { get; set; }
}

/// <summary>
/// The Qwen3-ASR text decoder (a qwen3vl GGUF) driven through llama.cpp. Prompt construction, sampling and the
/// repetition guard follow the old engine's QwenASREngine._build_prompt_embd / _decode / _safe_decode.
/// </summary>
public sealed unsafe class QwenDecoder : IDisposable
{
    public const int MaxNewTokens = 512;
    public const string AbortMarker = "====解码有误，强制熔断====";
    private const int PositionPlanes = 4; // qwen3vl M-RoPE expects 4 positions per embedding

    private readonly IntPtr _model;
    private readonly IntPtr _ctx;
    private readonly IntPtr _vocab;
    private readonly GgufEmbeddingTable _embeddings;
    private readonly int _eos, _imStart, _imEnd, _audioStart, _audioEnd, _asrText;

    private float* _embd;
    private int* _pos;
    private int* _nSeqId;
    private int** _seqId;
    private int* _seqIdStorage;
    private sbyte* _logits;
    private int _capacity;
    private bool _disposed;

    public int EmbeddingSize { get; }
    public int ContextSize { get; }
    public int BatchSize { get; }
    public bool UsesGpu { get; }
    public string? FallbackReason { get; }

    public QwenDecoder(string ggufPath, bool useGpu, int contextSize = 2048, int batchSize = 4096, Action<string>? log = null, bool allowCpuFallback = true)
    {
        if (contextSize < MaxNewTokens + 32 || batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(contextSize));
        LlamaBackend.EnsureInitialized();

        UsesGpu = useGpu && LlamaBackend.Devices().Any(d => d.IsGpu);
        _model = LoadModel(ggufPath, UsesGpu);
        if (_model == IntPtr.Zero && UsesGpu && allowCpuFallback)
        {
            FallbackReason = "llama.cpp could not load the model on the GPU";
            log?.Invoke($"{FallbackReason}, retrying on CPU.");
            UsesGpu = false;
            _model = LoadModel(ggufPath, gpu: false);
        }
        if (_model == IntPtr.Zero)
            throw new InvalidOperationException($"llama.cpp failed to load {ggufPath}");

        _vocab = LlamaNative.llama_model_get_vocab(_model);
        EmbeddingSize = LlamaNative.llama_model_n_embd(_model);
        _eos = LlamaNative.llama_vocab_eos(_vocab);

        var cp = LlamaNative.llama_context_default_params();
        cp.NCtx = (uint)contextSize;
        cp.NBatch = (uint)batchSize;
        cp.NUbatch = 512;
        cp.NSeqMax = 1;
        cp.Embeddings = 0;
        cp.PoolingType = 0;
        cp.FlashAttnType = 1;
        cp.OffloadKqv = 1;
        cp.NoPerf = 1;
        int cpu = Environment.ProcessorCount;
        cp.NThreads = Math.Max(1, cpu / 2);
        cp.NThreadsBatch = cpu;
        _ctx = LlamaNative.llama_init_from_model(_model, cp);
        if (_ctx == IntPtr.Zero)
        {
            LlamaNative.llama_model_free(_model);
            throw new InvalidOperationException("llama.cpp failed to create a context.");
        }
        ContextSize = (int)LlamaNative.llama_n_ctx(_ctx);

        BatchSize = (int)LlamaNative.llama_n_batch(_ctx);
        try
        {
            _embeddings = new GgufEmbeddingTable(ggufPath);
            if (_embeddings.EmbeddingSize != EmbeddingSize)
                throw new InvalidDataException($"Embedding size mismatch: {_embeddings.EmbeddingSize} vs {EmbeddingSize}");

            _imStart = TokenToId("<|im_start|>");
            _imEnd = TokenToId("<|im_end|>");
            _audioStart = TokenToId("<|audio_start|>");
            _audioEnd = TokenToId("<|audio_end|>");
            _asrText = TokenToId("<asr_text>");
            if (new[] { _imStart, _imEnd, _audioStart, _audioEnd, _asrText }.Any(t => t < 0))
                throw new InvalidDataException("Required speech model tokens are missing.");
        }
        catch
        {
            _embeddings?.Dispose();
            LlamaNative.llama_free(_ctx);
            LlamaNative.llama_model_free(_model);
            throw;
        }
    }

    private static IntPtr LoadModel(string path, bool gpu)
    {
        var mp = LlamaNative.llama_model_default_params();
        mp.NGpuLayers = -1;
        // A NULL-terminated, empty device list keeps everything on the CPU.
        IntPtr noDevices = IntPtr.Zero;
        if (!gpu)
            mp.Devices = (IntPtr)(&noDevices);
        var utf8 = Encoding.UTF8.GetBytes(path.Replace('\\', '/') + "\0");
        fixed (byte* p = utf8)
            return LlamaNative.llama_model_load_from_file(p, mp);
    }

    public int[] Tokenize(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        int max = bytes.Length + 32;
        var tokens = new int[max];
        int n;
        fixed (byte* b = bytes)
        fixed (int* t = tokens)
            n = LlamaNative.llama_tokenize(_vocab, b, bytes.Length, t, max, addSpecial: 0, parseSpecial: 1);
        if (n < 0)
        {
            tokens = new int[checked(-n)];
            fixed (byte* b = bytes)
            fixed (int* t = tokens)
                n = LlamaNative.llama_tokenize(_vocab, b, bytes.Length, t, tokens.Length, addSpecial: 0, parseSpecial: 1);
        }
        if (n < 0 || n > tokens.Length) throw new AsrInferenceException("模型分词失败");
        return tokens.AsSpan(0, n).ToArray();
    }

    public int TokenToId(string text)
    {
        var ids = Tokenize(text);
        return ids.Length > 0 ? ids[0] : -1;
    }

    public byte[] TokenToBytes(int token)
    {
        var buf = stackalloc byte[256];
        int n = LlamaNative.llama_token_to_piece(_vocab, token, buf, 256, 0, special: 1);
        if (n >= 0 && n <= 256) return new ReadOnlySpan<byte>(buf, n).ToArray();
        if (n >= 0) throw new AsrInferenceException("Invalid token piece length.");
        var large = new byte[checked(-n)];
        fixed (byte* output = large)
            n = LlamaNative.llama_token_to_piece(_vocab, token, output, large.Length, 0, special: 1);
        if (n < 0 || n > large.Length) throw new AsrInferenceException("Token decoding failed.");
        return large.AsSpan(0, n).ToArray();
    }

    /// <summary>
    /// Builds the prompt embeddings: system/user header, the audio frames, then the assistant header,
    /// optional "language X", &lt;asr_text&gt; and the already-recognized prefix text.
    /// </summary>
    public float[] BuildPrompt(ReadOnlySpan<float> audio, int audioFrames, string prefixText, string? context, string? language, out int total)
    {
        var prefix = new List<int> { _imStart };
        var contextTokens = Tokenize("system\n" + (string.IsNullOrEmpty(context) ? "You are a helpful assistant." : context));
        prefix.AddRange(contextTokens);
        prefix.Add(_imEnd);
        prefix.Add(_imStart);
        prefix.AddRange(Tokenize("user\n"));
        prefix.Add(_audioStart);

        var suffix = new List<int> { _audioEnd, _imEnd, _imStart };
        suffix.AddRange(Tokenize("assistant\n" + (string.IsNullOrEmpty(language) ? "" : "language " + language)));
        suffix.Add(_asrText);
        suffix.AddRange(Tokenize(prefixText));

        int e = EmbeddingSize;
        if (audioFrames <= 0 || (long)audioFrames * e != audio.Length) throw new ArgumentException("Invalid audio embedding shape.");
        int limit = Math.Min(BatchSize, ContextSize - MaxNewTokens);
        int excess = prefix.Count + audioFrames + suffix.Count - limit;
        if (excess > 0)
        {
            // Recognition hints are optional; never discard audio frames.
            int removable = Math.Max(0, contextTokens.Length - Tokenize("system\n").Length);
            int removed = Math.Min(excess, removable);
            prefix.RemoveRange(1 + contextTokens.Length - removed, removed);
        }
        total = prefix.Count + audioFrames + suffix.Count;
        DecodeLimits.GenerationBudget(total, ContextSize, BatchSize, e, checked(total * e));
        var embd = new float[(long)total * e];
        for (int i = 0; i < prefix.Count; i++)
            _embeddings.GetRow(prefix[i], embd.AsSpan(i * e, e));
        audio[..(audioFrames * e)].CopyTo(embd.AsSpan(prefix.Count * e));
        int offset = prefix.Count + audioFrames;
        for (int i = 0; i < suffix.Count; i++)
            _embeddings.GetRow(suffix[i], embd.AsSpan((offset + i) * e, e));
        return embd;
    }

    /// <summary>Decodes with temperature retries when the repetition guard trips (old _safe_decode).</summary>
    public DecodeResult SafeDecode(float[] embd, int total, int rollback, bool isLastChunk, float temperature, CancellationToken cancel = default)
    {
        DecodeResult result = new();
        for (int attempt = 0; attempt < 4; attempt++)
        {
            result = Decode(embd, total, rollback, isLastChunk, temperature, cancel);
            if (!result.Aborted)
                break;
            temperature += 0.3f;
            result.Text += AbortMarker;
        }
        return result;
    }

    public DecodeResult Decode(float[] embd, int total, int rollback, bool isLastChunk, float temperature, CancellationToken cancel = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancel.ThrowIfCancellationRequested();
        DecodeLimits.GenerationBudget(total, ContextSize, BatchSize, EmbeddingSize, embd.Length);
        if (rollback < 0) throw new ArgumentOutOfRangeException(nameof(rollback));
        foreach (float value in embd)
            if (!float.IsFinite(value)) throw new ArgumentException("Non-finite prompt embedding.");
        var result = new DecodeResult { PrefillTokens = total };
        EnsureCapacity(total);

        new ReadOnlySpan<float>(embd, 0, total * EmbeddingSize).CopyTo(new Span<float>(_embd, total * EmbeddingSize));
        for (int i = 0; i < total; i++)
        {
            _pos[i] = i;
            _pos[total + i] = i;
            _pos[2 * total + i] = i;
            _pos[3 * total + i] = 0;
            _nSeqId[i] = 1;
            _seqId[i][0] = 0;
            _logits[i] = (sbyte)(i == total - 1 ? 1 : 0);
        }
        var batch = new LlamaBatch { NTokens = total, Token = null, Embd = _embd, Pos = _pos, NSeqId = _nSeqId, SeqId = _seqId, Logits = _logits };

        LlamaNative.llama_memory_clear(LlamaNative.llama_get_memory(_ctx), 1);
        var sw = Stopwatch.StartNew();
        int rc = LlamaNative.llama_decode(_ctx, batch);
        result.PrefillSeconds = sw.Elapsed.TotalSeconds;
        if (rc != 0)
        {
            result.Failed = true;
            result.NativeCode = rc;
            return result;
        }

        var chain = LlamaNative.llama_sampler_chain_init(LlamaNative.llama_sampler_chain_default_params());
        if (temperature > 0)
        {
            LlamaNative.llama_sampler_chain_add(chain, LlamaNative.llama_sampler_init_top_k(50));
            LlamaNative.llama_sampler_chain_add(chain, LlamaNative.llama_sampler_init_temp(temperature));
            LlamaNative.llama_sampler_chain_add(chain, LlamaNative.llama_sampler_init_dist((uint)Random.Shared.Next(0, int.MaxValue)));
        }
        else
        {
            LlamaNative.llama_sampler_chain_add(chain, LlamaNative.llama_sampler_init_greedy());
        }

        sw.Restart();
        var text = new StringBuilder();
        var utf8 = new UTF8Encoding(false, false).GetDecoder();
        var chars = new char[512];
        var queue = new Queue<int>();
        var stable = new List<int>();
        try
        {
            int last = LlamaNative.llama_sampler_sample(chain, _ctx, -1);
            for (int step = 0; step < MaxNewTokens; step++)
            {
                cancel.ThrowIfCancellationRequested();
                if (last == _eos || last == _imEnd)
                    break;
                int token = last;
                int generatedCode = LlamaNative.llama_decode(_ctx, LlamaNative.llama_batch_get_one(&token, 1));
                if (generatedCode != 0) throw new AsrInferenceException($"模型生成文本失败（代码 {generatedCode}）");

                queue.Enqueue(last);
                if (queue.Count > rollback)
                {
                    int ready = queue.Dequeue();
                    stable.Add(ready);
                    AppendPiece(text, utf8, chars, TokenToBytes(ready), flush: false);
                }

                if (stable.Count > 15 && CountDistinctTail(stable, 15) <= 3)
                {
                    result.Aborted = true;
                    break;
                }

                last = LlamaNative.llama_sampler_sample(chain, _ctx, -1);
                result.GeneratedTokens++;
            }
        }
        finally
        {
            LlamaNative.llama_sampler_free(chain);
        }

        if (isLastChunk && !result.Aborted)
        {
            while (queue.Count > 0)
                AppendPiece(text, utf8, chars, TokenToBytes(queue.Dequeue()), flush: false);
            AppendPiece(text, utf8, chars, [], flush: true);
        }

        result.GenerateSeconds = sw.Elapsed.TotalSeconds;
        result.Text = text.ToString();
        return result;
    }

    private static int CountDistinctTail(List<int> tokens, int n)
    {
        var set = new HashSet<int>();
        for (int i = tokens.Count - n; i < tokens.Count; i++)
            set.Add(tokens[i]);
        return set.Count;
    }

    private static void AppendPiece(StringBuilder sb, System.Text.Decoder decoder, char[] chars, byte[] bytes, bool flush)
    {
        int count = decoder.GetChars(bytes, 0, bytes.Length, chars, 0, flush);
        sb.Append(chars, 0, count);
    }

    private void EnsureCapacity(int n)
    {
        if (n <= _capacity)
            return;
        FreeBuffers();
        _capacity = Math.Max(n, 256);
        _embd = (float*)NativeMemory.Alloc((nuint)((long)_capacity * EmbeddingSize), sizeof(float));
        _pos = (int*)NativeMemory.Alloc((nuint)(_capacity * PositionPlanes), sizeof(int));
        _nSeqId = (int*)NativeMemory.Alloc((nuint)_capacity, sizeof(int));
        _seqId = (int**)NativeMemory.Alloc((nuint)_capacity, (nuint)sizeof(int*));
        _seqIdStorage = (int*)NativeMemory.Alloc((nuint)_capacity, sizeof(int));
        _logits = (sbyte*)NativeMemory.Alloc((nuint)_capacity, sizeof(sbyte));
        for (int i = 0; i < _capacity; i++)
            _seqId[i] = _seqIdStorage + i;
    }

    private void FreeBuffers()
    {
        NativeMemory.Free(_embd);
        NativeMemory.Free(_pos);
        NativeMemory.Free(_nSeqId);
        NativeMemory.Free(_seqId);
        NativeMemory.Free(_seqIdStorage);
        NativeMemory.Free(_logits);
        _embd = null;
        _pos = null;
        _nSeqId = null;
        _seqId = null;
        _seqIdStorage = null;
        _logits = null;
        _capacity = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FreeBuffers();
        _embeddings.Dispose();
        LlamaNative.llama_free(_ctx);
        LlamaNative.llama_model_free(_model);
    }
}
