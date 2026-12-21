namespace CapsWriter.Core.Llm;

/// <summary>Counts actual wire bytes, including comments and incomplete SSE lines, before a parser allocates strings.</summary>
internal sealed class BoundedResponseStream(Stream inner, int limit) : Stream
{
    private long _read;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    private int Allowed(int requested) => (int)Math.Min(requested, Math.Max(1, limit - _read + 1));
    private int Count(int read)
    {
        _read += read;
        if (_read > limit) throw new LlmException(LlmErrorKind.InvalidResponse, "模型响应超过大小限制");
        return read;
    }
    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, Allowed(count)));
    public override int Read(Span<byte> buffer) => Count(inner.Read(buffer[..Allowed(buffer.Length)]));
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => Count(await inner.ReadAsync(buffer[..Allowed(buffer.Length)], cancellationToken).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false));
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
