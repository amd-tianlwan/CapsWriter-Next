using System.Reflection;
using System.Runtime.InteropServices;

namespace CapsWriter.Asr.Native;

/// <summary>
/// Loads llama.cpp, ggml, ONNX Runtime and DirectML from a single directory.
/// Must be called before any other type of this assembly touches native code.
/// </summary>
public static partial class NativeRuntime
{
    private static readonly Lock Gate = new();
    private static string? _directory;

    public static string Directory => _directory ?? throw new InvalidOperationException("NativeRuntime.Initialize has not been called.");

    public static bool IsInitialized => _directory != null;

    public static void Initialize(string directory)
    {
        lock (Gate)
        {
            directory = Path.GetFullPath(directory);
            if (_directory != null)
            {
                if (!string.Equals(_directory, directory, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"NativeRuntime is already initialized with {_directory}.");
                return;
            }

            foreach (var name in new[] { "llama.dll", "ggml.dll", "ggml-base.dll", "onnxruntime.dll" })
            {
                if (!File.Exists(Path.Combine(directory, name)))
                    throw new FileNotFoundException($"Native library {name} is missing in {directory}.", name);
            }

            _directory = directory;
            // Dependencies loaded by the native libraries themselves (DirectML.dll, ggml-base.dll, libomp.dll).
            SetDllDirectoryW(directory);
            NativeLibrary.SetDllImportResolver(typeof(NativeRuntime).Assembly, Resolve);
            NativeLibrary.SetDllImportResolver(typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly, Resolve);
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        var file = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? libraryName : libraryName + ".dll";
        var path = Path.Combine(_directory!, file);
        return File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero;
    }

    [LibraryImport("kernel32", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetDllDirectoryW(string path);
}
