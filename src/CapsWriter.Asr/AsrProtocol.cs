using System.Buffers.Binary;
using System.Text.Json;

namespace CapsWriter.Asr;

/// <summary>Length-prefixed frames on inherited pipes. A child has one request in flight and no shared files.</summary>
internal static class AsrProtocol
{
    public const int Version = 1;
    public const int MaxFrame = 8 * 1024 * 1024;
    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length > MaxFrame) throw new InvalidDataException("ASR protocol frame is too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxFrame) throw new InvalidDataException("Invalid ASR protocol frame length.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes) ?? throw new InvalidDataException("Empty ASR protocol message.");
    }
}

internal sealed record AsrHello(int Version, string Generation, string NativeDirectory, QwenAsrOptions Options, string? Diagnostic = null);
internal sealed record AsrReady(int Version, string Generation, AsrEngineInfo? Info, string? Error);
internal sealed record AsrCommand(int Version, string Generation, long Id, string Kind, string? Context = null, string? Language = null, byte[]? Audio = null);
internal sealed record AsrReply(int Version, string Generation, long Id, SegmentResult? Result, string? Error, bool InvalidRequest = false);
