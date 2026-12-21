using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;

namespace CapsWriter.Asr.Native;

/// <summary>
/// Reads rows of the token embedding tensor straight from a GGUF file and dequantizes them with the same
/// float32 arithmetic as gguf-py (which the old Python engine used), so prompt embeddings are bit-identical.
/// </summary>
internal sealed unsafe class GgufEmbeddingTable : IDisposable
{
    private const int QkK = 256;

    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _base;
    private readonly long _rowBytes;
    private bool _disposed;

    public int EmbeddingSize { get; }
    public int VocabSize { get; }
    public GgmlType Type { get; }

    public GgufEmbeddingTable(string path, string tensorName = "token_embd.weight")
    {
        var info = GgufHeader.FindTensor(path, tensorName)
                   ?? throw new InvalidDataException($"{tensorName} not found in {path}");
        if (info.Dims.Length != 2)
            throw new InvalidDataException($"{tensorName} has unexpected shape [{string.Join(',', info.Dims)}]");

        EmbeddingSize = checked((int)info.Dims[0]);
        VocabSize = checked((int)info.Dims[1]);
        Type = (GgmlType)info.Type;
        _rowBytes = Type switch
        {
            GgmlType.F32 => EmbeddingSize * 4L,
            GgmlType.F16 => EmbeddingSize * 2L,
            GgmlType.Q8_0 => EmbeddingSize / 32 * 34L,
            GgmlType.Q5_K => EmbeddingSize / QkK * 176L,
            GgmlType.Q6_K => EmbeddingSize / QkK * 210L,
            _ => throw new NotSupportedException($"Embedding type {Type} is not supported."),
        };

        _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        try
        {
            _view = _file.CreateViewAccessor(info.AbsoluteOffset, _rowBytes * VocabSize, MemoryMappedFileAccess.Read);
            byte* p = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            _base = p + _view.PointerOffset;
        }
        catch
        {
            _view?.Dispose();
            _file.Dispose();
            throw;
        }
    }

    public void GetRow(int token, Span<float> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)token >= (uint)VocabSize)
            throw new ArgumentOutOfRangeException(nameof(token));
        if (destination.Length < EmbeddingSize)
            throw new ArgumentException("Destination is too small.", nameof(destination));

        var row = _base + _rowBytes * token;
        switch (Type)
        {
            case GgmlType.F32:
                new ReadOnlySpan<float>(row, EmbeddingSize).CopyTo(destination);
                break;
            case GgmlType.F16:
                for (int i = 0; i < EmbeddingSize; i++)
                    destination[i] = (float)BitConverter.UInt16BitsToHalf(((ushort*)row)[i]);
                break;
            case GgmlType.Q8_0:
                for (int b = 0; b < EmbeddingSize / 32; b++)
                    DequantizeQ8_0(row + b * 34L, destination.Slice(b * 32, 32));
                break;
            case GgmlType.Q5_K:
                for (int b = 0; b < EmbeddingSize / QkK; b++)
                    DequantizeQ5K(row + b * 176L, destination.Slice(b * QkK, QkK));
                break;
            case GgmlType.Q6_K:
                for (int b = 0; b < EmbeddingSize / QkK; b++)
                    DequantizeQ6K(row + b * 210L, destination.Slice(b * QkK, QkK));
                break;
        }
    }

    private static float Half(byte* p) => (float)BitConverter.UInt16BitsToHalf(*(ushort*)p);

    private static void DequantizeQ8_0(byte* block, Span<float> y)
    {
        float d = Half(block);
        var x = (sbyte*)(block + 2);
        for (int i = 0; i < 32; i++)
            y[i] = x[i] * d;
    }

    // gguf-py Q5_K.dequantize_blocks: d*sc and dmin*m in float32, then d*q - dm per 32-value sub-block.
    private static void DequantizeQ5K(byte* block, Span<float> y)
    {
        float d = Half(block);
        float dmin = Half(block + 2);
        byte* scales = block + 4;
        byte* qh = block + 16;
        byte* qs = block + 48;

        Span<float> dsc = stackalloc float[8];
        Span<float> dm = stackalloc float[8];
        for (int j = 0; j < 4; j++)
        {
            int sc0 = scales[j] & 0x3F;
            int m0 = scales[4 + j] & 0x3F;
            int sc1 = (scales[8 + j] & 0x0F) | ((scales[j] >> 2) & 0x30);
            int m1 = (scales[8 + j] >> 4) | ((scales[4 + j] >> 2) & 0x30);
            dsc[j] = d * sc0;
            dm[j] = dmin * m0;
            dsc[4 + j] = d * sc1;
            dm[4 + j] = dmin * m1;
        }

        for (int b = 0; b < 8; b++)
        {
            byte* group = qs + (b >> 1) * 32;
            int shift = (b & 1) * 4;
            for (int l = 0; l < 32; l++)
            {
                int low = (group[l] >> shift) & 0x0F;
                int high = (qh[l] >> b) & 0x01;
                float q = low | (high << 4);
                float scaled = dsc[b] * q;
                y[b * 32 + l] = scaled - dm[b];
            }
        }
    }

    // gguf-py Q6_K.dequantize_blocks: value f of the block uses scale f/16; ql/qh are interleaved in halves of 128 values.
    private static void DequantizeQ6K(byte* block, Span<float> y)
    {
        byte* ql = block;
        byte* qh = block + 128;
        var scales = (sbyte*)(block + 192);
        float d = Half(block + 208);

        Span<float> ds = stackalloc float[16];
        for (int s = 0; s < 16; s++)
            ds[s] = d * scales[s];

        for (int f = 0; f < QkK; f++)
        {
            int row = f >> 5, col = f & 31;
            int half = f >> 7, nibble = (f & 127) >> 6, pos = f & 63;
            int low = (ql[half * 64 + pos] >> (4 * nibble)) & 0x0F;
            int high = (qh[(row >> 2) * 32 + col] >> (2 * (row & 3))) & 0x03;
            y[f] = ds[f >> 4] * ((low | (high << 4)) - 32);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _file.Dispose();
    }
}

internal enum GgmlType
{
    F32 = 0,
    F16 = 1,
    Q8_0 = 8,
    Q5_K = 13,
    Q6_K = 14,
}

internal sealed record GgufTensorInfo(string Name, long[] Dims, int Type, long AbsoluteOffset);

/// <summary>Minimal GGUF v2/v3 header parser.</summary>
internal static class GgufHeader
{
    public static GgufTensorInfo? FindTensor(string path, string tensorName)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

        if (reader.ReadUInt32() != 0x46554747) // "GGUF"
            throw new InvalidDataException($"{path} is not a GGUF file.");
        reader.ReadUInt32(); // version
        long tensorCount = checked((long)reader.ReadUInt64());
        long kvCount = checked((long)reader.ReadUInt64());

        long alignment = 32;
        for (long i = 0; i < kvCount; i++)
        {
            var key = ReadString(reader);
            var type = reader.ReadUInt32();
            if (key == "general.alignment" && type == 4)
            {
                alignment = reader.ReadUInt32();
                continue;
            }
            SkipValue(reader, type);
        }

        GgufTensorInfo? found = null;
        for (long i = 0; i < tensorCount; i++)
        {
            var name = ReadString(reader);
            int nDims = (int)reader.ReadUInt32();
            var dims = new long[nDims];
            for (int d = 0; d < nDims; d++)
                dims[d] = checked((long)reader.ReadUInt64());
            int type = (int)reader.ReadUInt32();
            long offset = checked((long)reader.ReadUInt64());
            if (name == tensorName)
                found = new GgufTensorInfo(name, dims, type, offset);
        }

        long dataStart = stream.Position;
        if (dataStart % alignment != 0)
            dataStart += alignment - dataStart % alignment;
        return found is null ? null : found with { AbsoluteOffset = dataStart + found.AbsoluteOffset };
    }

    private static string ReadString(BinaryReader reader)
    {
        long len = checked((long)reader.ReadUInt64());
        return Encoding.UTF8.GetString(reader.ReadBytes(checked((int)len)));
    }

    private static readonly int[] FixedSizes = [1, 1, 2, 2, 4, 4, 4, 1, -1, -2, 8, 8, 8];

    private static void SkipValue(BinaryReader reader, uint type)
    {
        int size = FixedSizes[type];
        if (size > 0)
        {
            reader.BaseStream.Seek(size, SeekOrigin.Current);
        }
        else if (size == -1)
        {
            long len = checked((long)reader.ReadUInt64());
            reader.BaseStream.Seek(len, SeekOrigin.Current);
        }
        else
        {
            uint itemType = reader.ReadUInt32();
            long count = checked((long)reader.ReadUInt64());
            if (itemType == 8)
            {
                for (long i = 0; i < count; i++)
                {
                    long len = checked((long)reader.ReadUInt64());
                    reader.BaseStream.Seek(len, SeekOrigin.Current);
                }
            }
            else
            {
                int itemSize = FixedSizes[itemType];
                if (itemSize <= 0)
                    throw new InvalidDataException("Nested GGUF arrays are not supported.");
                reader.BaseStream.Seek(itemSize * count, SeekOrigin.Current);
            }
        }
    }
}
