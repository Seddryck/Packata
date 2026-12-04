namespace Packata.Core.Contracts;

// Each payload is a slice of the descriptor's private UTF-8 buffer.
internal sealed class DeferredInlineJson
{
    private readonly byte[] _source;
    private readonly int _offset;
    private readonly int _length;
    private readonly Func<Stream, object?> _materialize;
    private readonly Lazy<object?> _value;

    internal DeferredInlineJson(byte[] source, int offset, int length, Func<Stream, object?> materialize)
    {
        (_source, _offset, _length, _materialize) = (source, offset, length, materialize);
        _value = new(Materialize);
    }

    internal bool IsMaterialized => _value.IsValueCreated;
    internal object? Value => _value.Value;
    internal bool IsArray => _source[_offset] == (byte)'[';
    internal Stream Open() => new MemoryStream(_source, _offset, _length, writable: false);

    internal object? Materialize()
    {
        using var stream = Open();
        return _materialize(stream);
    }
}
