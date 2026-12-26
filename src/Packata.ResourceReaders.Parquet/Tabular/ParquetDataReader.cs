using System.Data;
using ParquetSharp;
using PocketCsvReader;
using PocketReader = PocketCsvReader.Parquet.ParquetReader;

namespace Packata.ResourceReaders.Parquet.Tabular;

/// <summary>Reads Parquet rows through PocketCsvReader and preserves Packata's tabular column names.</summary>
public class ParquetDataReader : IDataReader
{
    private const int UnixEpochJulianDay = 2440588;
    private const int TicksPerMicrosecond = 10;
    private readonly List<IDataReader> _readers = [];
    private readonly CancellationToken _cancellationToken;
    private Column[] _columns = [];
    private int _index;
    private bool _hasCurrentRow;
    private bool _disposed;

    private ParquetDataReader(CancellationToken cancellationToken) => _cancellationToken = cancellationToken;

    /// <summary>Whether the Parquet row reader is available on the current operating system.</summary>
    /// <value>False on Alpine Linux.</value>
    public static bool IsAvailable => !OperatingSystem.IsLinux() || !File.Exists("/etc/alpine-release");

    public static Task<ParquetDataReader> CreateAsync(IEnumerable<Stream> streams) => CreateAsync(streams, CancellationToken.None);

    public static async Task<ParquetDataReader> CreateAsync(IEnumerable<Stream> streams, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(streams);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsAvailable) throw new ParquetRowReaderUnavailableException();

        var result = new ParquetDataReader(cancellationToken);
        var pocket = new PocketReader();
        try
        {
            foreach (var stream in streams)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var columns = await ReadColumnMetadataAsync(stream, cancellationToken).ConfigureAwait(false);
                var reader = pocket.ToDataReader(ReaderSource.From(stream, leaveOpen: true));
                result._readers.Add(reader);
                cancellationToken.ThrowIfCancellationRequested();
                if (columns.Length != reader.FieldCount)
                    throw new InvalidDataException("Parquet row and footer column counts differ.");
                if (result._readers.Count == 1) result._columns = columns;
                else if (!HaveSameSchema(result._columns, columns))
                    throw new InvalidOperationException("Inconsistent schema across parquet files.");
            }
            return result;
        }
        catch
        {
            ResourceDisposal.Run([result.Dispose], suppressFailures: true);
            throw;
        }
    }

    private static async Task<Column[]> ReadColumnMetadataAsync(Stream stream, CancellationToken token)
    {
        // The footer supplies literal leaf names. Splitting a qualified reader name would also split
        // a flat field such as "Sepal.Length", which must retain its original spelling.
        var position = stream.Position;
        try
        {
            await using var metadata = await global::Parquet.ParquetReader.CreateAsync(
                stream, leaveStreamOpen: true, cancellationToken: token).ConfigureAwait(false);
            return metadata.Schema.GetDataFields()
                .Select(field => new Column(field.Name, field.SchemaType.ToString(), field.ClrType)).ToArray();
        }
        finally { stream.Position = position; }
    }

    private static bool HaveSameSchema(Column[] first, Column[] next) =>
        first.Length == next.Length && first.Zip(next).All(pair =>
            pair.First.Name == pair.Second.Name && pair.First.Type == pair.Second.Type);

    public bool Read()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        _hasCurrentRow = false;
        while (!_disposed && _index < _readers.Count)
        {
            if (Current.Read()) return _hasCurrentRow = true;
            _index++;
        }
        return false;
    }

    private IDataReader Current => _readers[_index];
    public int FieldCount => _columns.Length;
    public string GetName(int i) => _columns[i].Name;
    public string GetDataTypeName(int i) => _columns[i].PhysicalType;
    public Type GetFieldType(int i) => _columns[i].Type switch
    {
        var type when type == typeof(ReadOnlyMemory<char>) => typeof(string),
        var type when type == typeof(ReadOnlyMemory<byte>) => typeof(byte[]),
        var type => type
    };
    public int GetOrdinal(string name)
    {
        for (var i = 0; i < _columns.Length; i++)
            if (_columns[i].Name == name) return i;
        throw new ArgumentException($"Column name '{name}' not found", nameof(name));
    }

    public object GetValue(int i)
    {
        var type = _columns[i].Type;
        // PocketCsvReader exposes the native logical values. Adapt the temporal types that
        // Parquet.Net exposed differently so values still agree with Packata's field metadata.
        return Current.GetValue(i) switch
        {
            DBNull => null!,
            Date date when type == typeof(DateTime) => DateTime.SpecifyKind(date.DateTime, DateTimeKind.Utc),
            Date date when type == typeof(DateOnly) => DateOnly.FromDateTime(date.DateTime),
            Int96 stamp when type == typeof(DateTime) => ReadLegacyTimestamp(stamp),
            DateTimeNanos stamp when type == typeof(DateTime) => stamp.DateTime,
            TimeSpan time when type == typeof(int) => checked((int)(time.Ticks / TimeSpan.TicksPerMillisecond)),
            TimeSpan time when type == typeof(long) => time.Ticks / TicksPerMicrosecond,
            TimeSpan time when type == typeof(TimeOnly) => TimeOnly.FromTimeSpan(time),
            TimeSpanNanos time when type == typeof(long) => time.Ticks,
            TimeSpanNanos time when type == typeof(TimeSpan) => time.TimeSpan,
            TimeSpanNanos time when type == typeof(TimeOnly) => TimeOnly.FromTimeSpan(time.TimeSpan),
            var value => value
        };
    }

    private static DateTime ReadLegacyTimestamp(Int96 stamp)
    {
        // INT96 stores nanoseconds since midnight followed by a Julian day number.
        var nanosSinceMidnight = ((long)(uint)stamp.B << 32) | (uint)stamp.A;
        var daysSinceEpoch = stamp.C - (long)UnixEpochJulianDay;
        var ticksAtMidnight = daysSinceEpoch * TimeSpan.TicksPerDay;
        var ticksSinceMidnight = nanosSinceMidnight / 100;
        return DateTime.SpecifyKind(DateTime.UnixEpoch.AddTicks(ticksAtMidnight + ticksSinceMidnight), DateTimeKind.Unspecified);
    }

    public object this[int i] => GetValue(i);
    public object this[string name] => GetValue(GetOrdinal(name));
    public bool IsDBNull(int i) => Current.IsDBNull(i);
    public int GetInt32(int i) => (int)GetValue(i);
    public long GetInt64(int i) => (long)GetValue(i);
    public string GetString(int i) => Current.GetString(i);
    public bool GetBoolean(int i) => Current.GetBoolean(i);
    public DateTime GetDateTime(int i) => (DateTime)GetValue(i);
    public char GetChar(int i) => Current.GetChar(i);
    public Guid GetGuid(int i) => Current.GetGuid(i);
    public short GetInt16(int i) => Current.GetInt16(i);
    public float GetFloat(int i) => Current.GetFloat(i);
    public double GetDouble(int i) => Current.GetDouble(i);
    public decimal GetDecimal(int i) => Current.GetDecimal(i);
    public int Depth => 0;
    public bool IsClosed => _disposed;
    public int RecordsAffected => -1;
    public void Close() => Dispose();
    public DataTable? GetSchemaTable() => throw new NotSupportedException();
    public bool NextResult() => false;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hasCurrentRow = false;
        ResourceDisposal.Run(_readers.Select(reader => (Action)reader.Dispose));
        GC.SuppressFinalize(this);
    }

    public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public long GetChars(int i, long fieldOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public IDataReader GetData(int i) => throw new NotSupportedException();
    public byte GetByte(int i) => throw new NotSupportedException();

    public int GetValues(object[] values)
    {
        if (!_hasCurrentRow) return 0;
        var length = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < length; i++) values[i] = GetValue(i);
        return length;
    }

    private sealed record Column(string Name, string PhysicalType, Type Type);
}
