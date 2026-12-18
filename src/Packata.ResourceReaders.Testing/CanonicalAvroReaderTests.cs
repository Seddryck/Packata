using System.Data;
using global::Avro;
using global::Avro.File;
using global::Avro.Generic;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.ResourceReaders.Avro;

namespace Packata.ResourceReaders.Testing;

public sealed class CanonicalAvroReaderTests
{
    private const string Fields = """{"name":"id","type":"int"},{"name":"note","type":["null","string"]}""";

    [TestCase(Codec.Type.Null)]
    [TestCase(Codec.Type.Deflate)]
    public async Task Reads_nullable_records_across_reordered_and_empty_containers(Codec.Type codec)
    {
        var empty = Container(Fields, codec);
        var first = Container(Fields, codec, [1, null]);
        var second = Container("""{"name":"note","type":["string","null"]},{"name":"id","type":"int"}""", codec, ["two", 2]);
        using (var reader = await Open(empty, first, second))
        {
            Assert.That(reader.FieldCount, Is.EqualTo(2));
            Assert.That(reader.GetName(0), Is.EqualTo("id"));
            Assert.That(reader.GetFieldType(1), Is.EqualTo(typeof(string)));
            Assert.That(reader.GetSchemaTable()!.Rows[1]["AllowDBNull"], Is.EqualTo(true));
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetInt32(0), Is.EqualTo(1));
            Assert.That(reader.IsDBNull(1), Is.True);
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetInt32(0), Is.EqualTo(2));
            Assert.That(reader["note"], Is.EqualTo("two"));
            Assert.That(reader.Read(), Is.False);
        }
        Assert.That(new[] { empty, first, second }.All(stream => !stream.CanRead), Is.True);
    }

    [Test]
    public async Task Empty_container_exposes_columns()
    {
        using var reader = await Open(Container(Fields, Codec.Type.Null));
        Assert.That(reader.FieldCount, Is.EqualTo(2));
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public async Task Reads_logical_and_binary_values()
    {
        var id = Guid.NewGuid();
        var date = new DateTime(2026, 8, 3, 0, 0, 0, DateTimeKind.Utc);
        var clock = TimeSpan.FromSeconds(42);
        var fields = """
            {"name":"id","type":{"type":"string","logicalType":"uuid"}},
            {"name":"day","type":{"type":"int","logicalType":"date"}},
            {"name":"clock","type":{"type":"long","logicalType":"time-micros"}},
            {"name":"amount","type":{"type":"bytes","logicalType":"decimal","precision":12,"scale":2}},
            {"name":"bytes","type":"bytes"}
            """;
        using var reader = await Open(Container(fields, Codec.Type.Null, [id, date, clock, new AvroDecimal(12.34m), new byte[] { 1, 2 }]));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetGuid(0), Is.EqualTo(id));
        Assert.That(reader.GetDateTime(1), Is.EqualTo(date));
        Assert.That(reader[2], Is.EqualTo(clock));
        Assert.That(reader.GetDecimal(3), Is.EqualTo(12.34m));
        Assert.That(reader[4], Is.EqualTo(new byte[] { 1, 2 }));
    }

    [TestCase("""{"type":"array","items":"int"}""")]
    [TestCase("""{"type":"map","values":"string"}""")]
    [TestCase("""{"type":"record","name":"Nested","fields":[]}""")]
    [TestCase("""["int","string"]""")]
    [TestCase("""{"type":"bytes","logicalType":"decimal","precision":29,"scale":2}""")]
    [TestCase("""{"type":"long","logicalType":"unknown"}""")]
    public async Task Unsupported_field_names_path_and_releases_stream(string type)
    {
        var stream = Container($$"""{"name":"unsupported","type":{{type}}}""", Codec.Type.Null);
        var failure = await Assert.ThrowsAsync<NotSupportedException>(async () => await Open(stream));
        Assert.That(failure!.Message, Does.Contain("0.avro").And.Contain("unsupported"));
        Assert.That(stream.CanRead, Is.False);
    }

    [Test]
    public async Task Incompatible_container_releases_all_streams()
    {
        var first = Container(Fields, Codec.Type.Null);
        var second = Container("""{"name":"id","type":"long"},{"name":"note","type":["null","string"]}""", Codec.Type.Null);
        var failure = await Assert.ThrowsAsync<NotSupportedException>(async () => await Open(first, second));
        Assert.That(failure!.Message, Does.Contain("1.avro").And.Contain("id"));
        Assert.That(first.CanRead || second.CanRead, Is.False);
    }

    [Test]
    public async Task Malformed_container_releases_stream()
    {
        var stream = new MemoryStream([1, 2, 3, 4]);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(async () => await Open(stream));
        Assert.That(failure!.Message, Does.Contain("0.avro"));
        Assert.That(stream.CanRead, Is.False);
    }

    [Test]
    public async Task Unsupported_codec_is_reported()
    {
        var stream = new MemoryStream();
        var encoder = new global::Avro.IO.BinaryEncoder(stream);
        encoder.WriteFixed([0x4f, 0x62, 0x6a, 1]);
        encoder.WriteMapStart();
        encoder.SetItemCount(2);
        encoder.StartItem();
        encoder.WriteString("avro.schema");
        encoder.WriteBytes(System.Text.Encoding.UTF8.GetBytes($$"""{"type":"record","name":"Row","fields":[{{Fields}}]}"""));
        encoder.StartItem();
        encoder.WriteString("avro.codec");
        encoder.WriteBytes("bzip2"u8.ToArray());
        encoder.WriteMapEnd();
        encoder.WriteFixed(new byte[16]);
        stream.Position = 0;
        var failure = await Assert.ThrowsAsync<NotSupportedException>(async () => await Open(stream));
        Assert.That(failure!.Message, Does.Contain("0.avro").And.Contain("bzip2").IgnoreCase);
        Assert.That(stream.CanRead, Is.False);
    }

    [Test]
    public async Task Corrupt_block_releases_every_stream_on_read_failure()
    {
        var original = Container(Fields, Codec.Type.Null, [1, null]);
        var bytes = original.ToArray();
        original.Dispose();
        bytes[^1] ^= 0xff;
        var corrupt = new MemoryStream(bytes);
        var next = Container(Fields, Codec.Type.Null);
        using var reader = await Open(corrupt, next);
        var failure = Assert.Throws<InvalidDataException>(() => reader.Read());
        Assert.That(failure!.Message, Does.Contain("0.avro"));
        Assert.That(reader.IsClosed, Is.True);
        Assert.That(corrupt.CanRead || next.CanRead, Is.False);
    }

    [Test]
    public async Task Reads_enum_and_fixed_values()
    {
        const string fields = """
            {"name":"colour","type":{"type":"enum","name":"Colour","symbols":["RED","BLUE"]}},
            {"name":"binary","type":{"type":"fixed","name":"Binary","size":2}}
            """;
        var schema = (RecordSchema)Schema.Parse($$"""{"type":"record","name":"Row","fields":[{{fields}}]}""");
        var colour = new GenericEnum((EnumSchema)schema.Fields[0].Schema, "RED");
        var binary = new GenericFixed((FixedSchema)schema.Fields[1].Schema, [3, 5]);
        using var reader = await Open(Container(fields, Codec.Type.Null, [colour, binary]));
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(string)));
        Assert.That(reader.GetFieldType(1), Is.EqualTo(typeof(byte[])));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetString(0), Is.EqualTo("RED"));
        Assert.That(reader[1], Is.EqualTo(new byte[] { 3, 5 }));
    }

    private static MemoryStream Container(string fields, Codec.Type codec, params object?[][] rows)
    {
        var schema = (RecordSchema)Schema.Parse($$"""{"type":"record","name":"Row","fields":[{{fields}}]}""");
        var stream = new MemoryStream();
        using (var writer = DataFileWriter<GenericRecord>.OpenWriter(new GenericDatumWriter<GenericRecord>(schema),
            stream, Codec.CreateCodec(codec), leaveOpen: true))
        {
            foreach (var values in rows)
            {
                var record = new GenericRecord(schema);
                for (var index = 0; index < values.Length; index++)
                    record.Add(schema.Fields[index].Name, values[index]);
                writer.Append(record);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private static async Task<IDataReader> Open(params MemoryStream[] streams)
    {
        var paths = streams.Select((_, index) => $"{index}.avro").ToArray();
        var endpoint = new DataEndpoint("data", "data", EndpointKind.File, null, new PathLocation(paths));
        return await ResourceReaderFactory.Create(options => options.AddAvro(), new Resolver(streams)).OpenAsync(endpoint);
    }

    private sealed class Resolver(MemoryStream[] streams) : IEndpointStreamResolver
    {
        public ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<Stream>(streams[int.Parse(Path.GetFileNameWithoutExtension(path))]);
    }
}
