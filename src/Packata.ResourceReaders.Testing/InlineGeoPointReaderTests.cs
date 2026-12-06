using System.Text;
using NetTopologySuite.Geometries;
using NUnit.Framework;
using Packata.Core;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.DataPackage;
using Packata.DataPackage.Mapping;
using Packata.ExtendedTypes;

namespace Packata.ResourceReaders.Testing;

public sealed class InlineGeoPointReaderTests
{
    private const string Descriptor = """
        {"resources":[{"name":"inline","data":[
          {"text":"4.35, 50.85","array":[4.35,50.85],"object":{"lat":50.85,"lon":4.35}},
          ["bad",[4.35],{"lon":"4.35","lat":50.85}],
          {"text":"SCHEMA","array":"FIELD","object":null},
          {"array":"SCHEMA"}
        ],"schema":{"missingValues":["SCHEMA"],"fields":[
          {"name":"text","type":"geopoint","format":"default"},
          {"name":"array","type":"geopoint","format":"array","missingValues":["FIELD"]},
          {"name":"object","type":"geopoint","format":"object"}
        ]}}]}
        """;

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Mapped_inline_geopoints_use_the_requested_representation(bool materialized, bool useNts)
    {
        var (endpoint, schema) = Load(materialized);
        var factory = ResourceReaderFactory.Create(options =>
        {
            if (useNts) options.UseNetTopologySuite();
        });
        using var reader = await factory.OpenAsync(endpoint, schema);

        Assert.That(reader.Read(), Is.True);
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            if (useNts)
            {
                Assert.That(reader.GetFieldType(ordinal), Is.EqualTo(typeof(Point)));
                var point = reader.GetFieldValue<Point>(ordinal);
                Assert.That(point.Coordinate, Is.EqualTo(new Coordinate(4.35, 50.85)));
                Assert.That(reader.GetValue(ordinal), Is.EqualTo(point));
            }
            else
            {
                Assert.That(reader.GetFieldType(ordinal), Is.EqualTo(typeof(GeoPoint)));
                Assert.That(reader.GetFieldValue<GeoPoint>(ordinal), Is.EqualTo(new GeoPoint(4.35, 50.85)));
                Assert.That(reader.GetValue(ordinal), Is.EqualTo(new GeoPoint(4.35, 50.85)));
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Inline_reads_distinguish_malformed_present_cells_and_effective_missing_values(bool materialized)
    {
        var (endpoint, schema) = Load(materialized);
        using var reader = await new ResourceReaderFactory().OpenAsync(endpoint, schema);
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.Read(), Is.True);
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            var field = reader.GetName(ordinal);
            Assert.That(reader.IsDBNull(ordinal), Is.False);
            Assert.That(() => reader[field], Throws.TypeOf<FormatException>().With.Message.Contains(field));
        }

        Assert.That(reader.Read(), Is.True);
        Assert.That(Enumerable.Range(0, 3).All(reader.IsDBNull), Is.True);
        Assert.That(reader.GetValues(new object[3]), Is.EqualTo(3));
        Assert.That(reader.GetValue(0), Is.SameAs(DBNull.Value));
        Assert.That(reader.GetValue(1), Is.SameAs(DBNull.Value));
        Assert.That(reader.GetValue(2), Is.SameAs(DBNull.Value));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.IsDBNull(0), Is.True);
        Assert.That(() => reader.GetValue(1), Throws.TypeOf<FormatException>());
    }

    [Test]
    public async Task Inline_fallback_converter_receives_typed_geopoints()
    {
        var (endpoint, schema) = Load(materialized: false);
        var factory = ResourceReaderFactory.Create(options =>
        {
            options.AddRepresentationProfile("PointDetails", field => field.LogicalType == "geopoint" ? typeof(PointDetails) : null);
            options.AddValueConverter<GeoPoint, PointDetails>(point => new(point.Longitude, point.Latitude), logicalType: "geopoint");
        });

        using var reader = await factory.OpenAsync(endpoint, schema);
        Assert.That(reader.GetFieldType(1), Is.EqualTo(typeof(PointDetails)));
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetFieldValue<PointDetails>(1), Is.EqualTo(new PointDetails(4.35, 50.85)));
    }

    [Test]
    public void Inline_fallback_converter_checks_the_declared_output()
    {
        var (endpoint, schema) = Load(materialized: true);
        var factory = ResourceReaderFactory.Create(options =>
        {
            options.AddRepresentationProfile("PointDetails", field => field.LogicalType == "geopoint" ? typeof(PointDetails) : null);
            options.AddValueConverter<GeoPoint, double>(point => point.Longitude, logicalType: "geopoint", targetType: typeof(PointDetails));
        });

        Assert.That(async () => await factory.OpenAsync(endpoint, schema),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("text").And.Message.Contains(typeof(double).FullName!));
    }

    private static (DataEndpoint Endpoint, DataSchema? Schema) Load(bool materialized)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Descriptor));
        var package = new DataPackageFactory().LoadFromStream(stream);
        var resource = package.Resources.Single();
        if (materialized) resource.Data = resource.Data;
        var contract = package.ToCanonicalContract().RequireValue();
        return (contract.Endpoints.Single(), contract.Assets.Single().Schema);
    }

    private sealed record PointDetails(double Longitude, double Latitude);
}
