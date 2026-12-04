using System.Collections;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Packata.Core;
using Packata.Core.Contracts;
using PocketCsvReader.Json;
using PocketCsvReader.Json.Configuration;

namespace Packata.ResourceReaders.Tabular;

internal sealed class InlineJsonDataReader : DbDataReader
{
    private static readonly JsonDocumentOptions ValueOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
    private static readonly JsonProfile Profile = new(allowComments: true, allowTrailingCommas: true);

    private readonly Stream _stream;
    private readonly JsonRows _source;
    private readonly string _endpointId;
    private readonly string[] _names;
    private readonly Type[] _types;
    private readonly bool _hasSchema;
    private bool _pending;
    private bool _hasRows;
    private bool _closed;
    private int _rowNumber;
    private object[]? _values;

    internal InlineJsonDataReader(DeferredInlineJson payload, DataSchema? schema, string endpointId)
    {
        if (!payload.IsArray)
            throw new ArgumentException("The value must be an enumerable collection of rows.", nameof(payload));

        _endpointId = endpointId;
        var fields = schema?.Fields ?? [];
        _hasSchema = fields.Count > 0;
        var mapper = new RuntimeTypeMapper();
        _names = fields.Select(field => field.Name).ToArray();
        _types = fields.Select(field => mapper.Resolve(field, TypeMappingOptions.LegacyCompatibility).RuntimeType!).ToArray();

        _stream = payload.Open();
        try
        {
            _source = new JsonRows(_stream);
            if (!_hasSchema && Peek())
            {
                if (_source.RowShape != '{')
                    throw new ArgumentException("Positional inline rows require a schema; rows without a schema must be string-keyed dictionaries.");
                _names = Enumerable.Range(0, _source.FieldCount).Select(_source.GetName).Distinct(StringComparer.Ordinal).ToArray();
                _types = _names.Select(_ => typeof(object)).ToArray();
            }
        }
        catch
        {
            _source?.Dispose();
            _stream.Dispose();
            throw;
        }
    }

    private bool Peek()
    {
        CheckOpen();
        if (_pending || _hasRows) return true;
        _pending = _source.Read();
        _hasRows = _pending;
        return _hasRows;
    }

    public override bool Read()
    {
        CheckOpen();
        _values = null;
        if (!_pending && !_source.Read()) return false;
        _pending = false;
        _hasRows = true;
        _rowNumber++;
        try
        {
            _values = _source.RowShape switch
            {
                '{' => ReadObject(),
                '[' when _hasSchema => ReadPositional(),
                '[' => throw new ArgumentException("Positional inline rows require a schema."),
                _ => throw new ArgumentException("Each inline row must be a string-keyed object or positional array.")
            };
            return true;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidCastException or OverflowException or JsonException)
        {
            throw new InlineJsonRowException(_endpointId, _rowNumber, error);
        }
    }

    private object[] ReadObject()
    {
        // Use the last value when a JSON object repeats a property, as Resource.Data does.
        var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < _source.FieldCount; index++)
            ordinals[_source.GetName(index)] = index;

        var values = new object[FieldCount];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = ordinals.TryGetValue(_names[index], out var ordinal)
                ? ReadField(ordinal, _types[index])
                : DBNull.Value;
        }
        return values;
    }

    private object ReadField(int ordinal, Type type)
    {
        // Preserve the JSON token type, including strings that look like numbers or dates.
        using var field = JsonDocument.Parse(_source.GetRawString(ordinal), ValueOptions);
        return InlineDataReader.ConvertValue(NativeValue(field.RootElement), type);
    }

    private object[] ReadPositional()
    {
        // PocketCsvReader.Json exposes an array row as a single field containing the original array.
        using var row = JsonDocument.Parse(_source.GetRawString(0), ValueOptions);
        var array = row.RootElement;
        var count = array.GetArrayLength();
        if (count != FieldCount)
            throw new ArgumentException($"A positional inline row contains {count} values but the schema defines {FieldCount} fields.");

        var values = new object[count];
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            values[index] = InlineDataReader.ConvertValue(NativeValue(item), _types[index]);
            index++;
        }
        return values;
    }

    private static object? NativeValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => ReadNumber(value),
        JsonValueKind.Array => value.EnumerateArray().Select(NativeValue).ToArray(),
        JsonValueKind.Object => ReadDictionary(value),
        _ => throw new InvalidDataException("A JSON value was expected.")
    };

    private static object ReadNumber(JsonElement value)
    {
        if (value.TryGetInt64(out var number)) return number;
        if (BigInteger.TryParse(value.GetRawText(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
            return integer;
        return value.GetDouble();
    }

    private static Dictionary<string, object?> ReadDictionary(JsonElement value)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            result[property.Name] = NativeValue(property.Value);
        return result;
    }

    public override int FieldCount => _names.Length;
    public override bool HasRows => Peek();
    public override bool IsClosed => _closed;
    public override int Depth => 0;
    public override int RecordsAffected => 0;
    public override object this[int ordinal] => GetValue(ordinal);
    public override object this[string name] => GetValue(GetOrdinal(name));
    public override string GetName(int ordinal) => _names[ordinal];
    public override Type GetFieldType(int ordinal) => _types[ordinal];
    public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

    public override int GetOrdinal(string name)
    {
        var index = Array.IndexOf(_names, name);
        if (index >= 0) return index;
        var match = -1;
        for (index = 0; index < _names.Length; index++)
        {
            if (!string.Equals(_names[index], name, StringComparison.OrdinalIgnoreCase)) continue;
            if (match >= 0) throw new ArgumentException($"Field '{name}' is ambiguous.", nameof(name));
            match = index;
        }
        return match >= 0 ? match : throw new ArgumentException($"Field '{name}' not found.", nameof(name));
    }

    public override object GetValue(int ordinal)
        => (_values ?? throw new InvalidOperationException("The reader is not positioned on a row."))[ordinal];

    public override int GetValues(object[] values)
    {
        var row = _values ?? throw new InvalidOperationException("The reader is not positioned on a row.");
        var length = Math.Min(values.Length, row.Length);
        Array.Copy(row, values, length);
        return length;
    }

    public override bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;
    public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);
    public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);
    public override char GetChar(int ordinal) => (char)GetValue(ordinal);
    public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);
    public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);
    public override double GetDouble(int ordinal) => (double)GetValue(ordinal);
    public override float GetFloat(int ordinal) => (float)GetValue(ordinal);
    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
    public override short GetInt16(int ordinal) => (short)GetValue(ordinal);
    public override int GetInt32(int ordinal) => (int)GetValue(ordinal);
    public override long GetInt64(int ordinal) => (long)GetValue(ordinal);
    public override string GetString(int ordinal) => (string)GetValue(ordinal);
    public override long GetBytes(int ordinal, long offset, byte[]? buffer, int start, int length)
        => Copy((byte[])GetValue(ordinal), offset, buffer, start, length);
    public override long GetChars(int ordinal, long offset, char[]? buffer, int start, int length)
        => Copy(GetString(ordinal).ToCharArray(), offset, buffer, start, length);

    private static long Copy<T>(T[] source, long offset, T[]? buffer, int start, int length)
    {
        if (buffer is null) return source.Length;
        if (offset >= source.Length) return 0;
        var count = Math.Min(length, source.Length - checked((int)offset));
        Array.Copy(source, offset, buffer, start, count);
        return count;
    }

    public override DataTable? GetSchemaTable()
    {
        using var table = new DataTable { Locale = CultureInfo.InvariantCulture };
        for (var index = 0; index < FieldCount; index++)
            table.Columns.Add(_names[index], _types[index]);
        using var reader = table.CreateDataReader();
        return reader.GetSchemaTable();
    }

    public override IEnumerator GetEnumerator() => new DbEnumerator(this);

    public override bool NextResult()
    {
        CheckOpen();
        return false;
    }

    public override void Close()
    {
        if (_closed) return;
        _closed = true;
        _values = null;
        try { _source.Dispose(); }
        finally { _stream.Dispose(); }
    }

    private void CheckOpen() => ObjectDisposedException.ThrowIf(_closed, this);

    private sealed class JsonRows(Stream stream) : JsonDataReader(stream, InlineJsonDataReader.Profile)
    {
        internal char RowShape => CurrentRecordMemory.Span.TrimStart()[0];
    }
}
