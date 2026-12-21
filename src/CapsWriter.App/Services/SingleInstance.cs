using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CapsWriter.App.Services;

/// <summary>
/// One running instance per user (and per data folder when CAPSWRITER_HOME points elsewhere, so a test instance
/// never talks to the real one). A second launch (e.g. files dropped onto the exe) hands its arguments to the
/// running instance through a named pipe and exits.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private static readonly string Id = "CapsWriter-Next-" + (WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName) + DataFolderSuffix();

    private static string DataFolderSuffix() =>
        Environment.GetEnvironmentVariable("CAPSWRITER_HOME") is { Length: > 0 } home
            ? "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(home).ToLowerInvariant())))[..12]
            : "";

    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Arguments from a later launch (raised on a background thread).</summary>
    public event Action<string[]>? Activated;

    private SingleInstance(Mutex mutex)
    {
        _mutex = mutex;
        _ = Task.Run(ListenAsync);
    }

    /// <summary>Returns the instance guard, or null after forwarding <paramref name="args"/> to the running instance.</summary>
    public static SingleInstance? TryStart(string[] args)
    {
        var mutex = new Mutex(true, @"Local\" + Id, out bool created);
        if (created)
            return new SingleInstance(mutex);
        mutex.Dispose();
        try
        {
            using var client = new NamedPipeClientStream(".", Id, PipeDirection.Out);
            client.Connect(3000);
            var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(args));
            client.Write(payload);
        }
        catch (Exception)
        {
            // The other instance is starting or exiting; nothing more to do.
        }
        return null;
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(Id, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var json = await reader.ReadToEndAsync(_stop.Token).ConfigureAwait(false);
                var args = JsonSerializer.Deserialize<string[]>(json) ?? [];
                Activated?.Invoke(args);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }
        _mutex.Dispose();
    }
}
