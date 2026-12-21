using System.Runtime.InteropServices;

namespace CapsWriter.Asr.Native;

// Bindings for llama.cpp build b10621 (native/include/llama.h). C bools are 1 byte, so they are bytes here.

[StructLayout(LayoutKind.Sequential)]
internal struct LlamaModelParams
{
    public IntPtr Devices;
    public IntPtr TensorBuftOverrides;
    public int NGpuLayers;
    public int SplitMode;
    public int LoadMode;
    public int MainGpu;
    public IntPtr TensorSplit;
    public IntPtr ProgressCallback;
    public IntPtr ProgressCallbackUserData;
    public IntPtr KvOverrides;
    public byte VocabOnly;
    public byte CheckTensors;
    public byte UseExtraBufts;
    public byte NoHost;
    public byte NoAlloc;
    public byte LoadMtp;
}

[StructLayout(LayoutKind.Sequential)]
internal struct LlamaContextParams
{
    public uint NCtx;
    public uint NBatch;
    public uint NUbatch;
    public uint NSeqMax;
    public uint NRsSeq;
    public uint NOutputsMax;
    public uint NOutputsMaxPerSeq;
    public int NThreads;
    public int NThreadsBatch;
    public int CtxType;
    public int RopeScalingType;
    public int PoolingType;
    public int AttentionType;
    public int FlashAttnType;
    public float RopeFreqBase;
    public float RopeFreqScale;
    public float YarnExtFactor;
    public float YarnAttnFactor;
    public float YarnBetaFast;
    public float YarnBetaSlow;
    public uint YarnOrigCtx;
    public float DefragThold;
    public IntPtr CbEval;
    public IntPtr CbEvalUserData;
    public int TypeK;
    public int TypeV;
    public IntPtr AbortCallback;
    public IntPtr AbortCallbackData;
    public byte Embeddings;
    public byte OffloadKqv;
    public byte NoPerf;
    public byte OpOffload;
    public byte SwaFull;
    public byte KvUnified;
    public IntPtr Samplers;
    public nuint NSamplers;
    public IntPtr CtxOther;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LlamaBatch
{
    public int NTokens;
    public int* Token;
    public float* Embd;
    public int* Pos;
    public int* NSeqId;
    public int** SeqId;
    public sbyte* Logits;
}

[StructLayout(LayoutKind.Sequential)]
internal struct LlamaSamplerChainParams
{
    public byte NoPerf;
}

internal static unsafe partial class LlamaNative
{
    private const string Llama = "llama";
    private const string Ggml = "ggml";          // backend registry
    private const string GgmlBase = "ggml-base"; // device objects

    public static readonly int ModelParamsSize = sizeof(LlamaModelParams);
    public static readonly int ContextParamsSize = sizeof(LlamaContextParams);
    public static readonly int BatchSize = sizeof(LlamaBatch);

    [LibraryImport(Ggml)]
    public static partial void ggml_backend_load_all_from_path(byte* dirPath);

    [LibraryImport(Ggml)]
    public static partial nuint ggml_backend_dev_count();

    [LibraryImport(Ggml)]
    public static partial IntPtr ggml_backend_dev_get(nuint index);

    [LibraryImport(GgmlBase)]
    public static partial IntPtr ggml_backend_dev_name(IntPtr device);

    [LibraryImport(GgmlBase)]
    public static partial IntPtr ggml_backend_dev_description(IntPtr device);

    [LibraryImport(GgmlBase)]
    public static partial int ggml_backend_dev_type(IntPtr device);

    [LibraryImport(Llama)]
    public static partial void llama_log_set(delegate* unmanaged[Cdecl]<int, byte*, void*, void> callback, void* userData);

    [LibraryImport(Llama)]
    public static partial void llama_backend_init();

    [LibraryImport(Llama)]
    public static partial void llama_backend_free();

    [LibraryImport(Llama)]
    public static partial IntPtr llama_print_system_info();

    [LibraryImport(Llama)]
    public static partial LlamaModelParams llama_model_default_params();

    [LibraryImport(Llama)]
    public static partial IntPtr llama_model_load_from_file(byte* pathModel, LlamaModelParams parameters);

    [LibraryImport(Llama)]
    public static partial void llama_model_free(IntPtr model);

    [LibraryImport(Llama)]
    public static partial IntPtr llama_model_get_vocab(IntPtr model);

    [LibraryImport(Llama)]
    public static partial int llama_model_n_embd(IntPtr model);

    [LibraryImport(Llama)]
    public static partial int llama_model_desc(IntPtr model, byte* buf, nuint bufSize);

    [LibraryImport(Llama)]
    public static partial LlamaContextParams llama_context_default_params();

    [LibraryImport(Llama)]
    public static partial IntPtr llama_init_from_model(IntPtr model, LlamaContextParams parameters);

    [LibraryImport(Llama)]
    public static partial void llama_free(IntPtr ctx);

    [LibraryImport(Llama)]
    public static partial uint llama_n_ctx(IntPtr ctx);

    [LibraryImport(Llama)]
    public static partial uint llama_n_batch(IntPtr ctx);

    [LibraryImport(Llama)]
    public static partial LlamaBatch llama_batch_get_one(int* tokens, int nTokens);

    [LibraryImport(Llama)]
    public static partial int llama_decode(IntPtr ctx, LlamaBatch batch);

    [LibraryImport(Llama)]
    public static partial IntPtr llama_get_memory(IntPtr ctx);

    [LibraryImport(Llama)]
    public static partial void llama_memory_clear(IntPtr mem, byte data);

    [LibraryImport(Llama)]
    public static partial int llama_tokenize(IntPtr vocab, byte* text, int textLen, int* tokens, int nTokensMax, byte addSpecial, byte parseSpecial);

    [LibraryImport(Llama)]
    public static partial int llama_token_to_piece(IntPtr vocab, int token, byte* buf, int length, int lstrip, byte special);

    [LibraryImport(Llama)]
    public static partial int llama_vocab_eos(IntPtr vocab);

    [LibraryImport(Llama)]
    public static partial int llama_vocab_n_tokens(IntPtr vocab);

    [LibraryImport(Llama)]
    public static partial LlamaSamplerChainParams llama_sampler_chain_default_params();

    [LibraryImport(Llama)]
    public static partial IntPtr llama_sampler_chain_init(LlamaSamplerChainParams parameters);

    [LibraryImport(Llama)]
    public static partial void llama_sampler_chain_add(IntPtr chain, IntPtr sampler);

    [LibraryImport(Llama)]
    public static partial IntPtr llama_sampler_init_greedy();

    [LibraryImport(Llama)]
    public static partial IntPtr llama_sampler_init_top_k(int k);

    [LibraryImport(Llama)]
    public static partial IntPtr llama_sampler_init_temp(float t);

    [LibraryImport(Llama)]
    public static partial IntPtr llama_sampler_init_dist(uint seed);

    [LibraryImport(Llama)]
    public static partial int llama_sampler_sample(IntPtr sampler, IntPtr ctx, int idx);

    [LibraryImport(Llama)]
    public static partial void llama_sampler_free(IntPtr sampler);
}
