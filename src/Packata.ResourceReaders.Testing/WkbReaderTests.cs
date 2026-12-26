using System.Data;
using System.Text;
using Moq;
using NetTopologySuite.Geometries;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.ExtendedTypes;
using Packata.ResourceReaders.Parquet;

namespace Packata.ResourceReaders.Testing;

public sealed class WkbReaderTests
{
    private static readonly byte[] PointBytes = Convert.FromHexString("0101000000000000000000F03F0000000000000040");

    [TestCase(false)]
    [TestCase(true)]
    public void Binary_Wkb_is_preserved_when_the_provider_reuses_its_buffer(bool readOnlyMemory)
    {
        var buffer = PointBytes.ToArray();
        object source = readOnlyMemory ? new ReadOnlyMemory<byte>(buffer) : (object)buffer;
        var inner = new Mock<IDataReader>();
        inner.Setup(row => row.GetOrdinal("shape")).Returns(0);
        inner.Setup(row => row.GetFieldType(0)).Returns(source.GetType());
        inner.Setup(row => row.GetValue(0)).Returns(source);
        var plan = ReaderBindingPlan.Create(Mock.Of<IDataEndpointReaderProvider>(), new DataSchema([Shape(null)]),
            [], [], ReaderBindingCatalog.ForApplication());
        plan.BindBinaryFields(inner.Object, []);
        using var reader = new OwnedDataReader(inner.Object, [], plan);

        var saved = reader.GetValue(0);
        Array.Clear(buffer);
        Assert.That(saved, Is.EqualTo(PointBytes));
    }

    [TestCase("hex", false)]
    [TestCase("base64", false)]
    [TestCase("hex", true)]
    [TestCase("Base64", true)]
    public async Task Delimited_reads_Wkb_and_applies_missing_values_before_decoding(string transport, bool useNts)
    {
        var encoded = transport == "hex" ? Convert.ToHexString(PointBytes) : Convert.ToBase64String(PointBytes);
        var schema = new DataSchema([new("id", "integer"), Shape(transport, SpatialSubtype.Point) with
        {
            Extensions = MissingValues("FIELD")
        }], Extensions: MissingValues("SCHEMA"));
        var factory = Factory(Encoding.UTF8.GetBytes($"id,shape\r\n1,{encoded}\r\n2,FIELD\r\n3\r\n4,SCHEMA\r\n"), useNts);
        object saved;
        using (var reader = await factory.OpenAsync(Endpoint("csv"), schema))
        {
            Assert.That(reader.GetFieldType(1), Is.EqualTo(useNts ? typeof(Point) : typeof(byte[])));
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.IsDBNull(1), Is.False);
            saved = useNts ? reader.GetFieldValue<Point>(1) : reader.GetFieldValue<byte[]>(1);
            Assert.That(reader.GetValue(1), Is.SameAs(saved));
            for (var index = 0; index < 2; index++)
            {
                Assert.That(reader.Read(), Is.True);
                Assert.That(reader.IsDBNull(1), Is.True);
                Assert.That(reader.GetValue(1), Is.SameAs(DBNull.Value));
            }

            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.IsDBNull(1), Is.False);
            Assert.That(() => reader.GetValue(1), Throws.TypeOf<FormatException>().With.Message.Contains("shape"));
        }

        AssertPoint(saved, useNts);
    }

    [TestCase(null, false)]
    [TestCase("binary", false)]
    [TestCase(null, true)]
    [TestCase("binary", true)]
    public void Delimited_requires_a_supported_transport_at_open(string? transport, bool useNts)
    {
        var factory = Factory(Encoding.UTF8.GetBytes("shape\r\n"), useNts);
        Assert.That(async () => await factory.OpenAsync(Endpoint("csv"), new([Shape(transport)])),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("shape").And.Message.Contains("hex").And.Message.Contains("base64"));
    }

    [TestCase("00", null, "invalid WKB")]
    [TestCase("0101000000000000000000F03F0000000000000040", SpatialSubtype.Polygon, "expects Polygon; found Point")]
    public async Task Delimited_reports_invalid_geometries(string hex, SpatialSubtype? subtype, string message)
    {
        var factory = Factory(Encoding.UTF8.GetBytes($"shape\r\n{hex}\r\n"), true);
        using var reader = await factory.OpenAsync(Endpoint("csv"), new([Shape("hex", subtype)]));
        Assert.That(reader.Read(), Is.True);
        Assert.That(() => reader.GetValue(0), Throws.TypeOf<FormatException>().With.Message.Contains(message));
    }

    [Test]
    public async Task Delimited_uses_schema_markers_and_exposes_geometry_without_subtype()
    {
        var encoded = Convert.ToBase64String(PointBytes);
        var factory = Factory(Encoding.UTF8.GetBytes($"shape\r\nMISSING\r\n{encoded}\r\n"), true);
        var schema = new DataSchema([Shape("base64")], Extensions: MissingValues("MISSING"));
        using var reader = await factory.OpenAsync(Endpoint("csv"), schema);
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(Geometry)));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetValue(0), Is.SameAs(DBNull.Value));
        Assert.That(reader.Read(), Is.True);
        AssertPoint(reader.GetFieldValue<Geometry>(0), true);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Parquet_binds_binary_Wkb_by_physical_name(bool useNts)
    {
        using var stream = new MemoryStream();
        var id = new global::Parquet.Schema.DataField<int>("id");
        var shape = new global::Parquet.Schema.DataField<byte[]>("payload");
        var nativeSchema = new global::Parquet.Schema.ParquetSchema(id, shape);
        await using (var writer = await global::Parquet.ParquetWriter.CreateAsync(nativeSchema, stream))
        {
            using var group = writer.CreateRowGroup();
            await group.WriteAsync<int>(id, new[] { 1, 2 }.AsMemory());
            await group.WriteAsync(shape, new[] { PointBytes, new byte[] { 0 } });
        }

        var schema = new DataSchema([Shape(null) with { PhysicalName = "payload" }, new("id", "integer")]);
        var factory = Factory(stream.ToArray(), useNts);
        object saved;
        using (var reader = await factory.OpenAsync(Endpoint("parquet"), schema))
        {
            Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(int)));
            Assert.That(reader.GetFieldType(1), Is.EqualTo(useNts ? typeof(Geometry) : typeof(byte[])));
            Assert.That(reader.Read(), Is.True);
            saved = useNts ? reader.GetFieldValue<Geometry>(1) : reader.GetFieldValue<byte[]>(1);
            Assert.That(reader.GetValue(1), Is.SameAs(saved));
            Assert.That(reader.Read(), Is.True);
            if (useNts) Assert.That(() => reader.GetValue(1), Throws.TypeOf<FormatException>().With.Message.Contains("invalid WKB"));
            else Assert.That(reader.GetValue(1), Is.EqualTo(new byte[] { 0 }));
        }

        AssertPoint(saved, useNts);
    }

    private static void AssertPoint(object value, bool useNts)
    {
        if (!useNts)
        {
            Assert.That(value, Is.EqualTo(PointBytes));
            return;
        }

        Assert.That(value, Is.TypeOf<Point>());
        var point = (Point)value;
        Assert.That(point.X, Is.EqualTo(1));
        Assert.That(point.Y, Is.EqualTo(2));
    }

    private static DataField Shape(string? transport, SpatialSubtype? subtype = null) => new("shape", "geometry")
    {
        Spatial = new(SpatialModel.Geometry, subtype, "EPSG:28992", Encoding: SpatialEncoding.Wkb)
        { TextTransport = transport }
    };

    private static ExtensionMetadata MissingValues(params string[] values)
        => ExtensionMetadata.For("datapackage", new Dictionary<string, object?> { ["missingValues"] = values });

    private static DataEndpoint Endpoint(string format)
        => new("source", "source", EndpointKind.File, null, new PathLocation(["source." + format]), new(format));

    private static ResourceReaderFactory Factory(byte[] bytes, bool useNts)
        => ResourceReaderFactory.Create(options =>
        {
            options.AddParquet();
            if (useNts) options.UseNetTopologySuite();
        }, new ByteStream(bytes));

    private sealed class ByteStream(byte[] bytes) : IEndpointStreamResolver
    {
        public ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<Stream>(new MemoryStream(bytes, writable: false));
    }
}
