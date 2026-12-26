using System.Data;
using System.Text.Json;
using Packata.Core.Reading;

namespace Packata.ResourceReaders;

internal sealed class OwnedDataReader : IDataReader, IOriginalColumnNames, IRawDataRecord
{
    private readonly IDataReader _inner;
    private readonly IDisposable[] _owned;
    private readonly ReaderBindingPlan? _plan;
    private readonly IReadOnlyDictionary<string, int>? _sourceOrdinals;
    private Dictionary<int, object>? _converted;
    private bool _disposed;
    private int? _scopeOrdinal;
    internal Packata.Core.Execution.BoundRuleScope? Scope { get; init; }
    internal CancellationToken ScopeCancellation { get; init; }
    internal Func<Exception, Exception>? ReadFailure { get; init; }

    internal OwnedDataReader(IDataReader inner, params IDisposable[] owned)
        : this(inner, owned, null)
    { }

    internal OwnedDataReader(IDataReader inner, IDisposable[] owned, ReaderBindingPlan? plan,
        IReadOnlyDictionary<string, int>? sourceOrdinals = null)
    {
        _inner = inner;
        _owned = owned;
        _plan = plan;
        _sourceOrdinals = sourceOrdinals;
    }

    public IReadOnlyList<string>? OriginalColumnNames
    {
        get
        {
            if (_inner is IOriginalColumnNames metadata) return metadata.OriginalColumnNames;
            if (_inner is PocketCsvReader.CsvDataReader { Fields: { } fields }) return Array.AsReadOnly(fields.ToArray());
            return null;
        }
    }

    public object this[int i] => Bound(i) is null ? _inner[i] : GetValue(i);
    public object this[string name] => _plan?.HasBindings == true ? this[GetOrdinal(name)] : _inner[name];
    public int Depth => _inner.Depth;
    public bool IsClosed => _inner.IsClosed;
    public int RecordsAffected => _inner.RecordsAffected;
    public int FieldCount => _inner.FieldCount;

    public void Close() => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _converted?.Clear();
        ResourceDisposal.Run(new[] { _inner }.Concat(_owned).Select(value => (Action)value.Dispose));
    }

    public bool GetBoolean(int i) => Bound(i) is null ? _inner.GetBoolean(i) : (bool)GetValue(i);
    public byte GetByte(int i) => Bound(i) is null ? _inner.GetByte(i) : (byte)GetValue(i);
    public char GetChar(int i) => Bound(i) is null ? _inner.GetChar(i) : (char)GetValue(i);
    public DateTime GetDateTime(int i) => Bound(i) is null ? _inner.GetDateTime(i) : (DateTime)GetValue(i);
    public decimal GetDecimal(int i) => Bound(i) is null ? _inner.GetDecimal(i) : (decimal)GetValue(i);
    public double GetDouble(int i) => Bound(i) is null ? _inner.GetDouble(i) : (double)GetValue(i);
    public float GetFloat(int i) => Bound(i) is null ? _inner.GetFloat(i) : (float)GetValue(i);
    public Guid GetGuid(int i) => Bound(i) is null ? _inner.GetGuid(i) : (Guid)GetValue(i);
    public short GetInt16(int i) => Bound(i) is null ? _inner.GetInt16(i) : (short)GetValue(i);
    public int GetInt32(int i) => Bound(i) is null ? _inner.GetInt32(i) : (int)GetValue(i);
    public long GetInt64(int i) => Bound(i) is null ? _inner.GetInt64(i) : (long)GetValue(i);
    public string GetString(int i) => Bound(i) is null ? _inner.GetString(i) : (string)GetValue(i);
    public IDataReader GetData(int i) => Bound(i) is null ? _inner.GetData(i) : (IDataReader)GetValue(i);
    public string GetDataTypeName(int i) => Bound(i) is { } field && (field.Converter is not null || field.Binding.Configuration is InlineFieldBinding)
        ? GetFieldType(i).Name : _inner.GetDataTypeName(i);
    public Type GetFieldType(int i) => Bound(i)?.Request.RuntimeType ?? _inner.GetFieldType(i);
    public string GetName(int i) => _inner.GetName(i);
    public int GetOrdinal(string name) => _inner.GetOrdinal(name);

    public long GetBytes(int i, long offset, byte[]? buffer, int bufferOffset, int length)
        => Bound(i) is null ? _inner.GetBytes(i, offset, buffer, bufferOffset, length)
            : Copy<byte>(((byte[])GetValue(i)).AsSpan(), offset, buffer, bufferOffset, length);

    public long GetChars(int i, long offset, char[]? buffer, int bufferOffset, int length)
        => Bound(i) is null ? _inner.GetChars(i, offset, buffer, bufferOffset, length)
            : Copy<char>(((string)GetValue(i)).AsSpan(), offset, buffer, bufferOffset, length);

    public DataTable? GetSchemaTable()
    {
        var table = _inner.GetSchemaTable();
        if (table is null || _plan?.HasBindings != true
            || !table.Columns.Contains("DataType") || !table.Columns.Contains("ColumnOrdinal"))
            return table;

        var copy = table.Copy();
        foreach (DataRow row in copy.Rows)
        {
            if (row["ColumnOrdinal"] is int ordinal && Bound(ordinal) is { } field)
                row["DataType"] = field.Request.RuntimeType;
        }
        return copy;
    }

    public object GetValue(int i)
    {
        if (Bound(i) is not { } field) return _inner.GetValue(i);
        if (field.Converter is null && !field.Request.IsWkb) return ReadNativeValue(i, field);

        if (_converted?.TryGetValue(i, out var cached) == true) return cached;

        var value = field.Converter is null ? ReadWkbValue(i, field) : ConvertValue(i, field);
        (_converted ??= []).Add(i, value);
        return value;
    }

    private object ReadWkbValue(int ordinal, ReaderBindingPlan.ResolvedField field)
    {
        if (IsWkbMissing(ordinal, field)) return DBNull.Value;
        var value = ReadSourceValue(ordinal, field);
        // Delimited parsers allocate the bytes. A binary provider may reuse its row buffer.
        if (_inner is not PocketCsvReader.CsvDataReader && value is byte[] bytes) value = bytes.ToArray();
        return ValidateRepresentation(value, field.Request);
    }

    private bool IsWkbMissing(int ordinal, ReaderBindingPlan.ResolvedField field)
        => _inner is PocketCsvReader.CsvDataReader
            ? GetRawValue(ordinal) is not string text || field.Request.MissingValues.Contains(text, StringComparer.Ordinal)
            : _inner.IsDBNull(ordinal) || MatchesMissingMarker(ordinal, field);

    private object? ReadSourceValue(int ordinal, ReaderBindingPlan.ResolvedField field)
    {
        var value = _inner.GetValue(ordinal);
        if (value is not (null or DBNull) && field.Binding.Configuration is InlineFieldBinding inline)
            return inline.Convert(value);
        return field.Request.IsWkb && value is ReadOnlyMemory<byte> bytes ? bytes.ToArray() : value;
    }

    private object ReadNativeValue(int ordinal, ReaderBindingPlan.ResolvedField field)
    {
        if (field.Request.MissingValues.Count > 0 && (_inner.IsDBNull(ordinal) || MatchesMissingMarker(ordinal, field)))
            return DBNull.Value;

        var value = ReadSourceValue(ordinal, field);
        if (value is string { Length: 0 } && field.Request.ValidateValue is not null && GetRawValue(ordinal) is null)
            return DBNull.Value;
        return ValidateRepresentation(value, field.Request);
    }

    public object? GetRawValue(int ordinal)
    {
        if (_inner is IRawDataRecord raw) return raw.GetRawValue(ordinal);
        if (_inner is not PocketCsvReader.CsvDataReader csv) return _inner.GetValue(ordinal);
        try
        {
            if (csv.IsDBNull(ordinal)) return null;
            var text = csv.GetString(ordinal);
            // PocketCsvReader exposes a short record as an empty string in the projected column.
            // Raw access distinguishes absent cells from explicitly supplied empty text.
            if (text.Length == 0) _ = csv.GetRawString(ordinal);
            return text;
        }
        catch (ArgumentOutOfRangeException) when (ordinal >= 0 && ordinal < (csv.Fields?.Length ?? csv.FieldCount))
        {
            // PocketCsvReader raises this when a declared header ordinal is absent from a short record.
            return null;
        }
    }

    public int GetValues(object[] values)
    {
        if (_plan?.HasBindings != true) return _inner.GetValues(values);
        ArgumentNullException.ThrowIfNull(values);
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++)
            values[i] = GetValue(i);
        return count;
    }

    public bool IsDBNull(int i)
    {
        if (Bound(i) is not { } field) return _inner.IsDBNull(i);
        if (field.Request.IsWkb) return IsWkbMissing(i, field);
        return field.Converter is null
            ? _inner.IsDBNull(i) || MatchesMissingMarker(i, field)
            : GetValue(i) is DBNull;
    }

    public bool NextResult()
    {
        _converted?.Clear();
        _scopeOrdinal = null;
        return _inner.NextResult();
    }

    public bool Read()
    {
        _converted?.Clear();
        if (Scope is not { } scope) return ReadInner();
        while (true)
        {
            ScopeCancellation.ThrowIfCancellationRequested();
            var hasRow = ReadInner();
            _scopeOrdinal ??= ScopeOrdinal(scope);
            if (!hasRow) return false;
            if (scope.Includes(GetRawValue(_scopeOrdinal.Value))) return true;
        }
    }

    private bool ReadInner()
    {
        try { return _inner.Read(); }
        catch (Exception error) when (!_disposed && (ReadFailure is not null || _inner.IsClosed))
        {
            ResourceDisposal.Run([Dispose], suppressFailures: true);
            if (error is not OperationCanceledException && ReadFailure is { } contextualize) throw contextualize(error);
            throw;
        }
    }

    private int ScopeOrdinal(Packata.Core.Execution.BoundRuleScope scope)
    {
        var names = Enumerable.Range(0, FieldCount).ToLookup(GetName, StringComparer.Ordinal);
        var matches = names[scope.Property].ToArray();
        if (matches.Length == 0) matches = names[scope.PhysicalColumn].ToArray();
        return matches.Length == 1 ? matches[0]
            : throw new Packata.Core.Execution.IncompleteRuleInputException("SCOPE_COLUMN_UNAVAILABLE");
    }

    private ReaderBindingPlan.ResolvedField? Bound(int ordinal)
    {
        if (_plan?.HasBindings != true) return null;
        if (_sourceOrdinals is not null && !_sourceOrdinals.TryGetValue(_inner.GetName(ordinal), out ordinal))
            return null;
        return _plan.TryGetField(ordinal, out var field) ? field : null;
    }

    private bool MatchesMissingMarker(int ordinal, ReaderBindingPlan.ResolvedField field)
        => field.Request.MissingValues.Count > 0
        && _plan!.GetUnconvertedText(_inner, ordinal) is { } text
        && field.Request.MissingValues.Contains(text, StringComparer.Ordinal);

    private object ConvertValue(int ordinal, ReaderBindingPlan.ResolvedField field)
    {
        if (field.Request.IsWkb ? IsWkbMissing(ordinal, field)
            : _inner.IsDBNull(ordinal) || MatchesMissingMarker(ordinal, field)) return DBNull.Value;
        var raw = ReadSourceValue(ordinal, field);
        if (raw is null or DBNull || (raw is string text && field.Request.MissingValues.Contains(text, StringComparer.Ordinal)))
            return DBNull.Value;

        var name = field.Request.Field.Name;
        var source = CheckValue(raw, field.Binding.RuntimeType, name);
        var converted = ValidateRepresentation(field.Converter!.Convert(source), field.Request);
        return converted switch
        {
            JsonElement json => json.Clone(),
            byte[] bytes => bytes.ToArray(),
            _ => converted
        };
    }

    private static object ValidateRepresentation(object? value, ReaderRepresentationRequest request)
    {
        var checkedValue = CheckValue(value, request.RuntimeType, request.Field.Name);
        if (checkedValue is not DBNull) request.ValidateValue?.Invoke(request.Field, checkedValue);
        return checkedValue;
    }

    private static object CheckValue(object? value, Type expected, string field)
    {
        if (value is null or DBNull) return DBNull.Value;
        if (RepresentationType.Accepts(expected, value)) return value;
        throw new InvalidOperationException(
            $"Binding for field '{field}' returned '{value.GetType().FullName}', expected '{expected.FullName}'.");
    }

    private static int Copy<T>(ReadOnlySpan<T> value, long offset, T[]? buffer, int bufferOffset, int length)
    {
        if (buffer is null) return value.Length;
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        var start = (int)Math.Min(offset, value.Length);
        var count = Math.Min(length, value.Length - start);
        value.Slice(start, count).CopyTo(buffer.AsSpan(bufferOffset, count));
        return count;
    }
}
