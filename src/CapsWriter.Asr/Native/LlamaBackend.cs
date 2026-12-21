using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace CapsWriter.Asr.Native;

/// <summary>Process-wide llama.cpp/ggml initialization and device listing.</summary>
public static unsafe class LlamaBackend
{
    private static readonly Lock Gate = new();
    private static bool _initialized;

    /// <summary>Receives llama.cpp log lines (level, text). Called from native threads.</summary>
    public static Action<int, string>? Log { get; set; }

    public static void EnsureInitialized()
    {
        lock (Gate)
        {
            if (_initialized)
                return;
            LlamaNative.llama_log_set(&OnLog, null);
            var dir = Encoding.UTF8.GetBytes(NativeRuntime.Directory + "\0");
            fixed (byte* p = dir)
                LlamaNative.ggml_backend_load_all_from_path(p);
            LlamaNative.llama_backend_init();
            _initialized = true;
        }
    }

    /// <summary>Backend devices ggml found, e.g. ("Vulkan0", "AMD Radeon(TM) 860M Graphics", Gpu).</summary>
    public static IReadOnlyList<BackendDevice> Devices()
    {
        EnsureInitialized();
        var list = new List<BackendDevice>();
        var count = LlamaNative.ggml_backend_dev_count();
        for (nuint i = 0; i < count; i++)
        {
            var dev = LlamaNative.ggml_backend_dev_get(i);
            list.Add(new BackendDevice(
                Marshal.PtrToStringUTF8(LlamaNative.ggml_backend_dev_name(dev)) ?? "",
                Marshal.PtrToStringUTF8(LlamaNative.ggml_backend_dev_description(dev)) ?? "",
                (BackendDeviceType)LlamaNative.ggml_backend_dev_type(dev)));
        }
        return list;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLog(int level, byte* text, void* userData)
    {
        try
        {
            var log = Log;
            if (log != null && text != null)
                log(level, Marshal.PtrToStringUTF8((IntPtr)text)?.TrimEnd('\n') ?? "");
        }
        catch
        {
            // Never let an exception cross into native code.
        }
    }
}

public enum BackendDeviceType
{
    Cpu = 0,
    Gpu = 1,
    IntegratedGpu = 2,
    Accelerator = 3,
}

public sealed record BackendDevice(string Name, string Description, BackendDeviceType Type)
{
    public bool IsGpu => Type is BackendDeviceType.Gpu or BackendDeviceType.IntegratedGpu;
}
