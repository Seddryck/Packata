using System.Data;
using System.Text;
using System.Text.Json;
using Chrononuensis;
using NetTopologySuite.Geometries;
using NUnit.Framework;
using Packata.Core;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.ExtendedTypes;

namespace Packata.ResourceReaders.Testing;

public class ExtendedTypesReaderTests
{
    private static readonly DataEndpoint Csv = new("data", "data", EndpointKind.File, null, new PathLocation(["data.csv"]));

    [Test]
    public async Task Activate_both_profiles_on_one_factory_without_affecting_other_factories()
    {
        var schema = new DataSchema(
        [
            new("year", "year"),
            new("period", "yearmonth"),
            new("geojson", "geojson"),
            new("location", "geopoint", Format: "array"),
            new("count", "integer", Format: "i64")
        ]);
        var input = "year,period,geojson,location,count\r\n"
            + "2026,2026-11,\"{\"\"type\"\":\"\"Point\"\",\"\"coordinates\"\":[4,50]}\",\"[4,50]\",3000000000\r\n";
        var streams = new CsvStream(input);
        var factory = ResourceReaderFactory.Create(options =>
        {
            options.UseNetTopologySuite();
            options.AddDelimited();
            options.UseChrononuensis();
        }, streams);

        using var extended = await factory.OpenAsync(Csv, schema);
        using var defaults = await new ResourceReaderFactory(streams).OpenAsync(Csv, schema);

        Assert.That(extended.Read(), Is.True);
        Assert.That(defaults.Read(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            AssertField(extended, 0, new Year(2026));
            AssertField(extended, 1, new YearMonth(2026, 11));
            Assert.That(extended.GetFieldType(2), Is.EqualTo(typeof(Geometry)));
            Assert.That(extended.GetValue(2), Is.TypeOf<Point>());
            Assert.That(extended.GetFieldType(3), Is.EqualTo(typeof(Point)));
            Assert.That(((Point)extended.GetValue(3)).Coordinate, Is.EqualTo(new Coordinate(4, 50)));
            AssertField(extended, 4, 3000000000L);

            AssertField(defaults, 0, 2026);
            AssertField(defaults, 1, "2026-11");
            Assert.That(defaults.GetFieldType(2), Is.EqualTo(typeof(JsonElement)));
            AssertField(defaults, 3, new GeoPoint(4, 50));
        }
    }

    [Test]
    public async Task Read_explicit_temporal_format_with_native_parser()
    {
        var factory = ResourceReaderFactory.Create(options => options.UseChrononuensis(),
            new CsvStream("period\r\n11-2026\r\n"));
        var schema = new DataSchema([new("period", "yearmonth", Format: "%m-%Y", Language: "en-US")]);

        using var reader = await factory.OpenAsync(Csv, schema);

        Assert.That(reader.Read(), Is.True);
        AssertField(reader, 0, new YearMonth(2026, 11));
    }

    [Test]
    public async Task Read_WKT_subtype_and_preserve_TopoJSON_as_JSON()
    {
        var factory = ResourceReaderFactory.Create(options => options.UseNetTopologySuite(),
            new CsvStream("shape,topology\r\nPOINT (4 50),\"{\"\"type\"\":\"\"Topology\"\"}\"\r\n"));
        var schema = new DataSchema(
        [
            new DataField("shape", "geometry")
            {
                Spatial = new(SpatialModel.Geometry, SpatialSubtype.Point, "EPSG:3857", Encoding: SpatialEncoding.Wkt)
            },
            new("topology", "geojson", Format: "topojson")
        ]);

        using var reader = await factory.OpenAsync(Csv, schema);

        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(Point)));
        Assert.That(((Point)reader.GetValue(0)).Coordinate, Is.EqualTo(new Coordinate(4, 50)));
        Assert.That(reader.GetFieldType(1), Is.EqualTo(typeof(JsonElement)));
        Assert.That(((JsonElement)reader.GetValue(1)).GetProperty("type").GetString(), Is.EqualTo("Topology"));

        var noProfile = new ResourceReaderFactory(new CsvStream("shape,topology\r\nPOINT (4 50),{}\r\n"));
        using var textReader = await noProfile.OpenAsync(Csv, schema);
        Assert.That(textReader.GetFieldType(0), Is.EqualTo(typeof(string)));
        Assert.That(textReader.Read(), Is.True);
        Assert.That(textReader.GetFieldValue<string>(0), Is.EqualTo("POINT (4 50)"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task HeterogeneousSpatialSetUsesGeometryAndChecksActualSubtype(bool reversed)
    {
        var schema = new DataSchema([new DataField("shape", "geometry")
        {
            Spatial = new(SpatialModel.Geometry, Crs: "EPSG:28992", Encoding: SpatialEncoding.Wkt)
            {
                SubTypes = reversed ? [SpatialSubtype.MultiPolygon, SpatialSubtype.Polygon] : [SpatialSubtype.Polygon, SpatialSubtype.MultiPolygon],
                AxisLayout = SpatialAxisLayout.XY
            }
        }]);
        var content = "shape,label\r\n\"POLYGON ((0 0,1 0,1 1,0 0))\",a\r\n"
            + "\"MULTIPOLYGON (((0 0,1 0,1 1,0 0)))\",b\r\nPOINT (0 0),c\r\nGEOMETRYCOLLECTION EMPTY,d\r\n,e\r\n";
        var missing = ExtensionMetadata.For("datapackage", new Dictionary<string, object?> { ["missingValues"] = new[] { "" } });
        schema = schema with { Fields = [schema.Fields[0] with { Nullable = true, Extensions = missing }, new("label", "string")] };
        var factory = ResourceReaderFactory.Create(options => options.UseNetTopologySuite(), new CsvStream(content));
        using var reader = await factory.OpenAsync(Csv, schema);
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(Geometry)));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetValue(0), Is.TypeOf<Polygon>());
        Assert.That(reader.GetFieldValue<Geometry>(0), Is.TypeOf<Polygon>());
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetValue(0), Is.TypeOf<MultiPolygon>());
        Assert.That(reader.GetFieldValue<Geometry>(0), Is.TypeOf<MultiPolygon>());
        Assert.That(reader.Read(), Is.True);
        Assert.That(() => reader.GetFieldValue<Geometry>(0), Throws.TypeOf<FormatException>().With.Message.Contains("Point"));
        Assert.That(reader.Read(), Is.True);
        Assert.That(() => reader.GetValue(0), Throws.TypeOf<FormatException>().With.Message.Contains("GeometryCollection"));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetValue(0), Is.SameAs(DBNull.Value));
    }

    [TestCase(null, null, typeof(Geometry), "POINT (0 0)", typeof(Point))]
    [TestCase(SpatialSubtype.Polygon, null, typeof(Polygon), "POLYGON EMPTY", typeof(Polygon))]
    [TestCase(null, new[] { SpatialSubtype.Polygon }, typeof(Polygon), "POLYGON EMPTY", typeof(Polygon))]
    [TestCase(null, new[] { SpatialSubtype.Point, SpatialSubtype.LineString }, typeof(Geometry), "LINESTRING EMPTY", typeof(LineString))]
    [TestCase(null, new[] { SpatialSubtype.MultiPoint, SpatialSubtype.MultiPolygon }, typeof(Geometry), "MULTIPOINT EMPTY", typeof(MultiPoint))]
    [TestCase(null, new[] { SpatialSubtype.Polygon, SpatialSubtype.GeometryCollection }, typeof(Geometry), "GEOMETRYCOLLECTION EMPTY", typeof(GeometryCollection))]
    [TestCase(SpatialSubtype.GeometryCollection, null, typeof(GeometryCollection), "GEOMETRYCOLLECTION EMPTY", typeof(GeometryCollection))]
    [TestCase(null, new[] { SpatialSubtype.GeometryCollection }, typeof(GeometryCollection), "GEOMETRYCOLLECTION EMPTY", typeof(GeometryCollection))]
    public async Task Spatial_field_type_matches_declared_subtype_domain(SpatialSubtype? scalar, SpatialSubtype[]? set,
        Type fieldType, string encoded, Type actualType)
    {
        var factory = ResourceReaderFactory.Create(options => options.UseNetTopologySuite(), new CsvStream("shape\r\n" + encoded + "\r\n"));
        var schema = new DataSchema([new DataField("shape", "geometry")
        {
            Spatial = new(SpatialModel.Geometry, scalar, "EPSG:28992", Encoding: SpatialEncoding.Wkt) { SubTypes = set }
        }]);
        using var reader = await factory.OpenAsync(Csv, schema);
        Assert.That(reader.GetFieldType(0), Is.EqualTo(fieldType));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetValue(0), Is.TypeOf(actualType));
        Assert.That(reader.GetFieldValue<Geometry>(0), Is.TypeOf(actualType));
    }

    [TestCase(SpatialAxisLayout.XYM, SpatialEncoding.Wkt, "POINT M (1 2 4)", false)]
    [TestCase(SpatialAxisLayout.XYZM, SpatialEncoding.Wkt, "POINT ZM (1 2 3 4)", true)]
    [TestCase(SpatialAxisLayout.XYM, SpatialEncoding.Wkb, "01D1070000000000000000F03F00000000000000400000000000001040", false)]
    [TestCase(SpatialAxisLayout.XYZM, SpatialEncoding.Wkb, "01B90B0000000000000000F03F000000000000004000000000000008400000000000001040", true)]
    public async Task ReaderPreservesMeasuredOrdinates(SpatialAxisLayout layout, SpatialEncoding encoding, string encoded, bool hasZ)
    {
        var factory = ResourceReaderFactory.Create(options => options.UseNetTopologySuite(), new CsvStream("shape\r\n" + encoded + "\r\n"));
        var schema = new DataSchema([new DataField("shape", "geometry")
        {
            Spatial = new(SpatialModel.Geometry, Crs: "EPSG:28992", Encoding: encoding)
            { SubTypes = [SpatialSubtype.Point], AxisLayout = layout, TextTransport = encoding == SpatialEncoding.Wkb ? "hex" : null }
        }]);
        using var reader = await factory.OpenAsync(Csv, schema);
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(Point)));
        Assert.That(reader.Read(), Is.True);
        var point = reader.GetFieldValue<Point>(0);
        Assert.That(point.CoordinateSequence.HasZ, Is.EqualTo(hasZ));
        Assert.That(point.CoordinateSequence.HasM, Is.True);
        Assert.That(point.M, Is.EqualTo(4));
        if (hasZ) Assert.That(point.Z, Is.EqualTo(3));
    }

    [TestCase(SpatialAxisLayout.XYZ, true)]
    [TestCase(SpatialAxisLayout.XYM, false)]
    public async Task SpatialGeoJsonPreservesZAndReportsUnsupportedMeasures(SpatialAxisLayout layout, bool supported)
    {
        const string json = """{"type":"Point","coordinates":[1,2,3]}""";
        var content = $"shape,label\r\n\"{json.Replace("\"", "\"\"")}\",a\r\n";
        var factory = ResourceReaderFactory.Create(options => options.UseNetTopologySuite(), new CsvStream(content));
        var schema = new DataSchema([new DataField("shape", "geometry")
        {
            Spatial = new(SpatialModel.Geometry, Crs: "OGC:CRS84", Encoding: SpatialEncoding.GeoJson) { AxisLayout = layout }
        }, new("label", "string")]);
        if (!supported)
        {
            Assert.That(async () => await factory.OpenAsync(Csv, schema), Throws.TypeOf<NotSupportedException>().With.Message.Contains("measures"));
            return;
        }
        using var reader = await factory.OpenAsync(Csv, schema);
        Assert.That(reader.GetFieldType(0), Is.EqualTo(typeof(Geometry)));
        Assert.That(reader.Read(), Is.True);
        Assert.That(((Point)reader.GetFieldValue<Geometry>(0)).Z, Is.EqualTo(3));
    }

    [TestCase("Feature")]
    [TestCase("FeatureCollection")]
    public async Task Reject_GeoJSON_values_that_do_not_represent_a_geometry(string kind)
    {
        var content = $"shape\r\n\"{{\"\"type\"\":\"\"{kind}\"\"}}\"\r\n";
        var fallbackCalls = 0;
        var factory = ResourceReaderFactory.Create(options =>
        {
            options.UseNetTopologySuite();
            options.AddValueConverter<JsonElement, Geometry>(_ =>
            {
                fallbackCalls++;
                return new Point(0, 0);
            }, logicalType: "geojson");
        }, new CsvStream(content));
        using var reader = await factory.OpenAsync(Csv, new DataSchema([new("shape", "geojson")]));

        Assert.That(reader.Read(), Is.True);
        Assert.That(() => reader.GetValue(0), Throws.InstanceOf<FormatException>());
        Assert.That(fallbackCalls, Is.Zero);
    }

    [Test]
    public void Report_an_unavailable_binding_on_the_inline_reader()
    {
        var factory = ResourceReaderFactory.Create(options => options.UseChrononuensis());
        var endpoint = new DataEndpoint("data", "data", EndpointKind.Inline, null,
            new InlineLocation(new[] { new object[] { "2026" } }));
        var schema = new DataSchema([new("year", "year")]);

        Assert.That(async () => await factory.OpenAsync(endpoint, schema),
            Throws.TypeOf<NotSupportedException>().With.Message.Contains("year").And.Message.Contains("Chrononuensis"));
    }

    private static void AssertField<T>(IDataReader reader, int index, T value)
    {
        Assert.That(reader.GetFieldType(index), Is.EqualTo(typeof(T)));
        Assert.That(reader.GetValue(index), Is.EqualTo(value));
    }

    private sealed class CsvStream(string content) : IEndpointStreamResolver
    {
        public ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(content), writable: false));
    }
}
