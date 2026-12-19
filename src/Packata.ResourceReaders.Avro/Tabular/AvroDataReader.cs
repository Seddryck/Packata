using System.Data;
using System.Globalization;
using System.Text.Json;
using global::Avro;
using global::Avro.IO;
using PocketCsvReader;
using PocketAvroReader = PocketCsvReader.Avro.AvroReader;

namespace Packata.ResourceReaders.Avro.Tabular;

/// <summary>Streams flat records from Avro object container files.</summary>
public sealed class AvroDataReader : IDataReader
{
    private readonly List<IDataReader> _readers = [];
    private readonly IReadOnlyList<string> _paths;
    private Column[] _columns;
    private int _file;
    private object[]? _values;
    private bool _closed;

    internal AvroDataReader(IReadOnlyList<Stream> streams, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        _paths = paths;
        _columns = [];
        try
        {
            for (var index = 0; index < streams.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = paths[index];
                try
                {
                    _readers.Add(OpenFile(streams[index], index == 0));
                }
                catch (PlatformNotSupportedException error)
                {
                    throw new PlatformNotSupportedException($"Avro file '{path}': {error.Message}", error);
                }
                catch (NotSupportedException error)
                {
                    throw new NotSupportedException($"Avro file '{path}': {error.Message}", error);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    throw new InvalidDataException($"Cannot open Avro file '{path}': {error.Message}", error);
                }
            }
        }
        catch
        {
            DisposeReaders(suppressFailures: true);
            throw;
        }
    }

    private IDataReader OpenFile(Stream stream, bool first)
    {
        var header = new AvroHeaderStream(stream);
        try
        {
            var columns = ReadColumns(header);
            if (first)
                _columns = columns;
            else
                ValidateShape(columns);

            header.Replay();
            return new PocketAvroReader().ToDataReader(
                ReaderSource.From(header, leaveOpen: false), _columns.Select(column => column.Name).ToArray());
        }
        catch
        {
            header.Dispose();
            throw;
        }
    }

    private static Column[] ReadColumns(Stream header)
    {
        var decoder = new BinaryDecoder(header);
        var magic = new byte[4];
        decoder.ReadFixed(magic);
        if (!magic.AsSpan().SequenceEqual("Obj\u0001"u8))
            throw new InvalidDataException("Invalid Avro object container signature.");

        var metadata = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var count = decoder.ReadMapStart(); count > 0; count = decoder.ReadMapNext())
        {
            for (long index = 0; index < count; index++)
                metadata.Add(decoder.ReadString(), decoder.ReadBytes());
        }

        var codec = metadata.TryGetValue("avro.codec", out var encodedCodec)
            ? System.Text.Encoding.UTF8.GetString(encodedCodec) : "null";
        if (codec is not ("null" or "deflate" or "snappy" or "zstandard" or "bzip2" or "xz"))
            throw new NotSupportedException($"Unsupported Avro codec '{codec}'.");

        if (!metadata.TryGetValue("avro.schema", out var schemaBytes))
            throw new InvalidDataException("Missing Avro writer schema.");

        var schemaText = System.Text.Encoding.UTF8.GetString(schemaBytes);
        if (Schema.Parse(schemaText) is not RecordSchema record)
            throw new NotSupportedException("The writer schema must be a flat record.");

        // Retain original annotations that the schema parser may otherwise ignore.
        using var schema = JsonDocument.Parse(schemaBytes);
        var rawFields = schema.RootElement.GetProperty("fields").EnumerateArray().ToArray();
        return record.Fields.Select((field, index) => ReadColumn(field, rawFields[index].GetProperty("type"))).ToArray();
    }

    private static Column ReadColumn(Field field, JsonElement raw)
    {
        var schema = field.Schema;
        var nullable = schema.Tag == Schema.Type.Null;
        if (schema is UnionSchema union)
        {
            if (union.Schemas.Count != 2 || !union.Schemas.Any(branch => branch.Tag == Schema.Type.Null))
                throw Unsupported(field.Name, "only unions of null and one scalar are supported");
            var index = union.Schemas[0].Tag == Schema.Type.Null ? 1 : 0;
            schema = union.Schemas[index];
            raw = raw[index];
            nullable = true;
        }

        string? annotation = raw.ValueKind == JsonValueKind.Object && raw.TryGetProperty("logicalType", out var logical)
            ? logical.GetString() : null;
        if (annotation is not null && schema is not LogicalSchema)
            throw Unsupported(field.Name, $"invalid or unsupported logical type '{annotation}'");

        if (schema is LogicalSchema logicalSchema)
        {
            var name = logicalSchema.LogicalTypeName;
            var kind = name;
            Type type;
            switch (name)
            {
                case "date":
                case "timestamp-millis":
                case "timestamp-micros":
                case "local-timestamp-millis":
                case "local-timestamp-micros":
                    type = typeof(DateTime);
                    break;
                case "time-millis":
                case "time-micros":
                    type = typeof(TimeSpan);
                    break;
                case "uuid":
                    type = typeof(Guid);
                    break;
                case "decimal":
                    using (var json = JsonDocument.Parse(logicalSchema.ToString()))
                    {
                        var precision = json.RootElement.GetProperty("precision").GetInt32();
                        var scale = json.RootElement.TryGetProperty("scale", out var value) ? value.GetInt32() : 0;
                        if (precision is < 1 or > 28 || scale < 0 || scale > precision)
                            throw Unsupported(field.Name, "decimal requires precision 1–28 and scale 0–precision");
                        kind = $"decimal({precision},{scale})";
                    }
                    type = typeof(decimal);
                    break;
                default:
                    throw Unsupported(field.Name, $"unsupported logical type '{name}'");
            }
            return new Column(field.Name, type, kind, nullable);
        }

        var physical = schema.Tag switch
        {
            Schema.Type.Null => typeof(object),
            Schema.Type.Boolean => typeof(bool),
            Schema.Type.Int => typeof(int),
            Schema.Type.Long => typeof(long),
            Schema.Type.Float => typeof(float),
            Schema.Type.Double => typeof(double),
            Schema.Type.String or Schema.Type.Enumeration => typeof(string),
            Schema.Type.Bytes or Schema.Type.Fixed => typeof(byte[]),
            _ => throw Unsupported(field.Name, $"unsupported schema '{schema.Tag}'")
        };
        var shape = schema is FixedSchema fixedSchema ? $"fixed({fixedSchema.Size})" : schema.Tag.ToString();
        return new Column(field.Name, physical, shape, nullable);
    }

    private static NotSupportedException Unsupported(string field, string reason) =>
        new($"Field '{field}': {reason}.");

    private void ValidateShape(Column[] columns)
    {
        var byName = columns.ToDictionary(column => column.Name, StringComparer.Ordinal);
        foreach (var column in _columns)
        {
            if (!byName.TryGetValue(column.Name, out var other) || other != column)
                throw Unsupported(column.Name, "column shape differs from the first container");
        }
        foreach (var column in columns)
        {
            if (!_columns.Any(first => first.Name == column.Name))
                throw Unsupported(column.Name, "column is absent from the first container");
        }
    }

    public bool Read()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        _values = null;
        try
        {
            while (_file < _readers.Count)
            {
                var reader = _readers[_file];
                if (!reader.Read())
                {
                    _file++;
                    continue;
                }

                _values = _columns.Select((column, ordinal) => ConvertValue(reader.GetValue(ordinal), column)).ToArray();
                return true;
            }
            return false;
        }
        catch (Exception error)
        {
            _closed = true;
            DisposeReaders(suppressFailures: true);
            throw new InvalidDataException($"Cannot read Avro file '{_paths[_file]}': {error.Message}", error);
        }
    }

    private static object ConvertValue(object value, Column column) => value switch
    {
        DBNull => value,
        string text when column.Type == typeof(Guid) => Guid.Parse(text),
        byte[] bytes when column.Type == typeof(Guid) => new Guid(bytes, bigEndian: true),
        DateTimeOffset stamp when column.Shape.StartsWith("local-timestamp-", StringComparison.Ordinal) => stamp.DateTime,
        DateTimeOffset stamp => stamp.UtcDateTime,
        _ => value
    };

    public int FieldCount => _columns.Length;
    public bool IsClosed => _closed;
    public int Depth => 0;
    public int RecordsAffected => -1;
    public object this[int ordinal] => GetValue(ordinal);
    public object this[string name] => GetValue(GetOrdinal(name));
    public string GetName(int ordinal) => _columns[ordinal].Name;
    public Type GetFieldType(int ordinal) => _columns[ordinal].Type;
    public string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;

    public int GetOrdinal(string name)
    {
        var ordinal = Array.FindIndex(_columns, column => column.Name == name);
        return ordinal >= 0 ? ordinal : throw new IndexOutOfRangeException($"Field '{name}' not found.");
    }

    public object GetValue(int ordinal) =>
        (_values ?? throw new InvalidOperationException("The reader is not positioned on a row."))[ordinal];

    public int GetValues(object[] values)
    {
        var row = _values ?? throw new InvalidOperationException("The reader is not positioned on a row.");
        var length = Math.Min(values.Length, row.Length);
        Array.Copy(row, values, length);
        return length;
    }

    public bool IsDBNull(int ordinal) => GetValue(ordinal) is DBNull;
    public bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);
    public byte GetByte(int ordinal) => (byte)GetValue(ordinal);
    public char GetChar(int ordinal) => (char)GetValue(ordinal);
    public DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);
    public decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);
    public double GetDouble(int ordinal) => (double)GetValue(ordinal);
    public float GetFloat(int ordinal) => (float)GetValue(ordinal);
    public Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
    public short GetInt16(int ordinal) => (short)GetValue(ordinal);
    public int GetInt32(int ordinal) => (int)GetValue(ordinal);
    public long GetInt64(int ordinal) => (long)GetValue(ordinal);
    public string GetString(int ordinal) => (string)GetValue(ordinal);
    public IDataReader GetData(int ordinal) => throw new NotSupportedException();
    public long GetBytes(int ordinal, long offset, byte[]? buffer, int start, int length) =>
        Copy((byte[])GetValue(ordinal), offset, buffer, start, length);
    public long GetChars(int ordinal, long offset, char[]? buffer, int start, int length) =>
        Copy(GetString(ordinal).ToCharArray(), offset, buffer, start, length);

    private static long Copy<T>(T[] source, long offset, T[]? buffer, int start, int length)
    {
        if (buffer is null) return source.Length;
        if (offset >= source.Length) return 0;
        var count = Math.Min(length, source.Length - checked((int)offset));
        Array.Copy(source, offset, buffer, start, count);
        return count;
    }

    public DataTable? GetSchemaTable()
    {
        using var table = new DataTable { Locale = CultureInfo.InvariantCulture };
        foreach (var column in _columns)
            table.Columns.Add(new DataColumn(column.Name, column.Type) { AllowDBNull = column.Nullable });
        using var reader = table.CreateDataReader();
        return reader.GetSchemaTable();
    }

    public bool NextResult() => false;
    public void Close() => Dispose();

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _values = null;
        DisposeReaders(suppressFailures: false);
    }

    private void DisposeReaders(bool suppressFailures) =>
        ResourceDisposal.Run(_readers.Select(reader => (Action)reader.Dispose), suppressFailures);

    private sealed record Column(string Name, Type Type, string Shape, bool Nullable);
}
