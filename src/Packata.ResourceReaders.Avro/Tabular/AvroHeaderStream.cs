namespace Packata.ResourceReaders.Avro.Tabular;

// Record just the OCF metadata while inspecting the writer schema, then replay
// it into the native reader. The original stream is owned by ResourceReaderFactory.
internal sealed class AvroHeaderStream(Stream source) : Stream
{
    private MemoryStream? _header = new();
    private bool _replaying;

    public void Replay()
    {
        _header!.Position = 0;
        _replaying = true;
    }

    public override int Read(Span<byte> buffer)
    {
        if (!_replaying)
        {
            var count = source.Read(buffer);
            _header!.Write(buffer[..count]);
            return count;
        }

        if (_header is not null)
        {
            var count = _header.Read(buffer);
            if (count > 0) return count;
            _header.Dispose();
            _header = null;
        }

        return source.Read(buffer);
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    public override bool CanRead => source.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _header?.Dispose();
        base.Dispose(disposing);
    }
}
