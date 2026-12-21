using System.Text;
using NUnit.Framework;
using Packata.Core;
using Packata.Core.Contracts;
using Packata.OpenDataContract.Mapping;
using Packata.OpenDataContract.Serialization.Yaml;

namespace Packata.OpenDataContract.Testing.Mapping;

public sealed class SpatialMappingTests
{
    private static readonly OdcsMappingOptions SpatialOptions = new() { EnableSpatialRfc0048 = true };

    [TestCase("geometry", SpatialModel.Geometry)]
    [TestCase("geography", SpatialModel.Geography)]
    public void Map_SameCoordinates_PreservesDeclaredSpatialModel(string type, SpatialModel expected)
    {
        var native = Load(Field(type, "{subType: Point, crs: 'OGC:CRS84', dimensions: XY, encoding: geojson}"));
        var result = native.ToCanonicalContract(SpatialOptions);
        var field = result.RequireValue().Assets.Single().Schema!.Fields.Single();
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(field.Spatial!.Model, Is.EqualTo(expected));
        Assert.That(field.Spatial.SubType, Is.EqualTo(SpatialSubtype.Point));
        Assert.That(field.Spatial.Crs, Is.EqualTo("OGC:CRS84"));
        Assert.That(FieldTypeResolver.Resolve(field, TypeMappingOptions.Strict).RuntimeType, Is.EqualTo(typeof(System.Text.Json.JsonElement)));
        Assert.That(native.Schema[0].Properties[0].Examples!.Single(), Does.Contain("[4.35,50.85]"));
    }

    [TestCase(SpatialAxisLayout.XY, 2, "[-180, -90, 180, 90]")]
    [TestCase(SpatialAxisLayout.XYZ, 3, "[-180, -90, 0, 180, 90, 100]")]
    [TestCase(SpatialAxisLayout.XYM, 3, "[-180, -90, 180, 90]")]
    [TestCase(SpatialAxisLayout.XYZM, 4, "[-180, -90, 0, 0, 180, 90, 100, 10]")]
    public void NativeRoundTrip_PreservesSpatialOptionsAndScalarKinds(SpatialAxisLayout layout, int dimensions, string bbox)
    {
        var yaml = Field("geography", $"{{subType: Point, crs: 'OGC:CRS84', dimensions: {layout}, encoding: ewkb, algorithm: karney, bbox: {bbox}, orientation: counterclockwise, epoch: 2024.5}}");
        var first = Load(yaml);
        var second = Load(new DataContractSerializer().Serialize(first));
        foreach (var native in new[] { first, second })
        {
            var result = native.ToCanonicalContract(SpatialOptions);
            Assert.That(result.Diagnostics, Is.Empty);
            var field = result.RequireValue().Assets[0].Schema!.Fields[0];
            var spatial = field.Spatial!;
            Assert.That(spatial.Model, Is.EqualTo(SpatialModel.Geography));
            Assert.That(spatial.AxisLayout, Is.EqualTo(layout));
            Assert.That(spatial.CoordinateCount, Is.EqualTo(dimensions));
            Assert.That(spatial.Crs, Is.EqualTo("OGC:CRS84"));
            Assert.That(spatial.Encoding, Is.EqualTo(SpatialEncoding.Ewkb));
            Assert.That(spatial.Algorithm, Is.EqualTo("karney"));
            Assert.That(spatial.Orientation, Is.EqualTo("counterclockwise"));
            Assert.That(spatial.Epoch, Is.EqualTo(2024.5));
            Assert.That(spatial.BoundingBox, Has.Count.EqualTo(layout == SpatialAxisLayout.XYM ? 4 : dimensions * 2));
            Assert.That(spatial.BoundingBox!.First(), Is.EqualTo(-180));
            Assert.That(field.Extensions["odcs"]["logicalTypeOptions"], Is.Not.Null);
        }
    }

    [TestCase("Point", SpatialSubtype.Point)]
    [TestCase("LineString", SpatialSubtype.LineString)]
    [TestCase("Polygon", SpatialSubtype.Polygon)]
    [TestCase("MultiPoint", SpatialSubtype.MultiPoint)]
    [TestCase("MultiLineString", SpatialSubtype.MultiLineString)]
    [TestCase("MultiPolygon", SpatialSubtype.MultiPolygon)]
    [TestCase("GeometryCollection", SpatialSubtype.GeometryCollection)]
    public void Map_SpatialSubtype_IsIndependentOfDefaultClrRepresentation(string subtype, SpatialSubtype expected)
    {
        var result = Load(Field("geometry", $"{{subType: {subtype}, crs: 'EPSG:3857', encoding: wkt}}"))
            .ToCanonicalContract(SpatialOptions);
        Assert.That(result.Diagnostics, Is.Empty);
        var field = result.RequireValue().Assets[0].Schema!.Fields[0];
        Assert.That(field.Spatial!.SubType, Is.EqualTo(expected));
        Assert.That(FieldTypeResolver.Resolve(field, TypeMappingOptions.Strict).RuntimeType, Is.EqualTo(typeof(string)));
    }

    [TestCase("Polygon", 1, false)]
    [TestCase("[Polygon]", 1, true)]
    [TestCase("[Polygon, MultiPolygon]", 2, true)]
    [TestCase(null, 0, false)]
    public void NativeRoundTrip_PreservesSubtypeAlternativesAndTheirShape(string? subtype, int count, bool array)
    {
        var options = subtype is null ? "{crs: 'OGC:CRS84'}" : $"{{crs: 'OGC:CRS84', subType: {subtype}}}";
        var native = Load(Field("geometry", options));
        var reloaded = Load(new DataContractSerializer().Serialize(native));
        var spatial = reloaded.ToCanonicalContract(SpatialOptions).RequireValue().Assets[0].Schema!.Fields[0].Spatial!;
        Assert.That(spatial.AllowedSubtypes, Has.Count.EqualTo(count));
        Assert.That(spatial.SubTypes is not null, Is.EqualTo(array));
        Assert.That(spatial.SingleSubtype, Is.EqualTo(count == 1 ? SpatialSubtype.Polygon : (SpatialSubtype?)null));
    }

    [Test]
    public void Map_ProposedTypes_RequireOptInAndPreserveAbsentDeclarations()
    {
        var native = Load(Field("geography", "{crs: 'OGC:CRS84'}"));
        var standard = native.ToCanonicalContract();
        Assert.That(standard.Diagnostics.Single().Code, Is.EqualTo("SPATIAL_PROFILE"));
        Assert.That(standard.Value!.Assets[0].Schema!.Fields[0].Spatial, Is.Null);
        var field = native.ToCanonicalContract(SpatialOptions).RequireValue().Assets[0].Schema!.Fields[0];
        Assert.That(field.Spatial!.Crs, Is.EqualTo("OGC:CRS84"));
        Assert.That(field.Spatial.Dimensions, Is.Null);
        Assert.That(field.Spatial.Encoding, Is.Null);
        Assert.That(FieldTypeResolver.Resolve(field, TypeMappingOptions.Strict).RuntimeType, Is.Null);
    }

    [TestCase("geometry", "{crs: 'EPSG:4326', algorithm: karney}")]
    [TestCase("geography", "{dimensions: 5}")]
    [TestCase("geography", "{dimensions: two}")]
    [TestCase("geography", "{dimensions: '3'}")]
    [TestCase("geography", "{dimensions: 3.5}")]
    [TestCase("geography", "{crs: 4326}")]
    [TestCase("geography", "{subType: FeatureCollection}")]
    [TestCase("geography", "{encoding: topojson}")]
    [TestCase("geography", "{encoding: unknown}")]
    [TestCase("geometry", "{encoding: WKT}")]
    [TestCase("geography", "{crs: 'EPSG:3857'}")]
    [TestCase("geography", "{encoding: '0'}")]
    [TestCase("geography", "{encoding: ''}")]
    [TestCase("geography", "{algorithm: unknown}")]
    [TestCase("geography", "{orientation: clockwise}")]
    [TestCase("geography", "{epoch: unknown}")]
    [TestCase("geography", "{epoch: '2024.5'}")]
    [TestCase("geography", "{unknownOption: true}")]
    [TestCase("geography", "{bbox: [0, 0, 1]}")]
    [TestCase("geography", "{bbox: [0, bad, 1, 1]}")]
    [TestCase("geography", "{bbox: [0, '0', 1, 1]}")]
    [TestCase("geography", "{bbox: text}")]
    public void Map_InvalidOptions_ProducesActionableDiagnostics(string type, string options)
    {
        var result = Load(Field(type, options)).ToCanonicalContract(SpatialOptions);
        Assert.That(result.Diagnostics.Any(d => (d.Code == "SPATIAL_OPTIONS" || d.Code.StartsWith("SPATIAL_CRS_", StringComparison.Ordinal))
            && d.Severity == MappingSeverity.Error), Is.True);
        Assert.That(result.Value!.Assets[0].Schema!.Fields[0].Extensions["odcs"]["logicalTypeOptions"], Is.Not.Null);
    }

    [TestCase("postgresql", "geometry(Point,4326)")]
    [TestCase("oracle", "SDO_GEOMETRY")]
    [TestCase("snowflake", "GEOGRAPHY")]
    public void Map_NativePhysicalTypes_RetainsBoundSourceProvider(string provider, string physicalType)
    {
        var native = Load(Field("geography", "{subType: Point, crs: 'OGC:CRS84'}", physicalType)
            + $"\nservers:\n  - {{server: source, type: {provider}, host: localhost}}\n");
        var result = native.ToCanonicalContract(SpatialOptions);
        Assert.That(result.Diagnostics, Is.Empty);
        var field = result.RequireValue().Assets[0].Schema!.Fields[0];
        Assert.That(field.PhysicalType, Is.EqualTo(physicalType));
        Assert.That(field.PhysicalTypeContext, Is.EqualTo(new PhysicalTypeContext(Provider: provider, Server: "source")));
        Assert.That(field.Spatial!.Model, Is.EqualTo(SpatialModel.Geography));
    }

    [Test]
    public void Map_UnqualifiedPhysicalType_DoesNotInferVendorFromToken()
    {
        var native = Load(Field("geography", "{crs: 'OGC:CRS84', encoding: wkb}", "GEOGRAPHY"));
        var result = native.ToCanonicalContract(SpatialOptions);
        Assert.That(result.Diagnostics.Single().Code, Is.EqualTo("SPATIAL_PHYSICAL_CONTEXT"));
        Assert.That(result.Value!.Assets[0].Schema!.Fields[0].PhysicalTypeContext, Is.Null);
        var ambiguous = Load(Field("geography", "{crs: 'OGC:CRS84', encoding: wkb}", "GEOGRAPHY") + """

            servers:
              - {server: one, type: postgresql, host: localhost}
              - {server: two, type: snowflake, host: localhost}
            """).ToCanonicalContract(SpatialOptions);
        Assert.That(ambiguous.Diagnostics.Select(d => d.Code), Does.Contain("SPATIAL_PHYSICAL_CONTEXT"));
        Assert.That(ambiguous.Value!.Assets[0].Schema!.Fields[0].PhysicalTypeContext, Is.Null);
    }

    [Test]
    public void Map_ExplicitContext_ReusesConfigurableBindingsAndDetectsConflicts()
    {
        var native = Load(Field("geography", "{crs: 'OGC:CRS84', encoding: wkb}", "GEOGRAPHY"));
        var property = native.Schema[0].Properties[0];
        property.CustomProperties.Add(new() { Property = "physicalTypeContext", Vendor = "packata",
            Value = new Dictionary<string, object> { ["provider"] = "snowflake", ["dialect"] = "snowflake" } });
        var result = native.ToCanonicalContract(SpatialOptions);
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.RequireValue().Assets[0].Schema!.Fields[0].PhysicalTypeContext!.Provider, Is.EqualTo("snowflake"));
        var disabled = SpatialOptions with { Field = OdcsMappingOptions.NoCustomPropertyBindings.Field };
        Assert.That(native.ToCanonicalContract(disabled).Diagnostics.Single().Code, Is.EqualTo("SPATIAL_PHYSICAL_CONTEXT"));
        property.CustomProperties[0].Property = "storage";
        property.CustomProperties[0].Vendor = "acme";
        var renamed = SpatialOptions with { Field = new() { PhysicalTypeContext = OdcsBindingOverride.ForVendor("acme", "storage") } };
        Assert.That(native.ToCanonicalContract(renamed).Diagnostics, Is.Empty);
        native.Servers = Load("servers: [{server: source, type: postgresql, host: localhost}]").Servers;
        Assert.That(native.ToCanonicalContract(renamed).Diagnostics.Single().Code, Is.EqualTo("SPATIAL_PHYSICAL_CONTEXT_CONFLICT"));
    }

    [TestCase("{provider: snowflake, dialect: snowflake}", false)]
    [TestCase("{dialect: postgis}", false)]
    [TestCase("{}", true)]
    [TestCase("unknown", true)]
    public void Map_YamlPhysicalContext_UsesTypedCustomPropertyPayload(string context, bool invalid)
    {
        var native = Load(Field("geography", "{crs: 'OGC:CRS84', encoding: wkb}", "GEOGRAPHY")
            + $"\n        customProperties:\n          - {{property: physicalTypeContext, vendor: packata, value: {context}}}\n");
        var result = native.ToCanonicalContract(SpatialOptions);
        Assert.That(result.Diagnostics.Any(d => d.Severity == MappingSeverity.Error), Is.EqualTo(invalid));
        if (!invalid) Assert.That(result.RequireValue().Assets[0].Schema!.Fields[0].PhysicalTypeContext, Is.Not.Null);
    }

    [Test]
    public void Map_AbsentSpatialOptions_WarnsAboutUnspecifiedCrs()
    {
        var native = Load("schema: [{name: places, properties: [{name: location, logicalType: geography, physicalType: GEOGRAPHY}]}]");
        var result = native.ToCanonicalContract(SpatialOptions);
        Assert.That(result.Diagnostics.Select(d => d.Code), Does.Contain("SPATIAL_CRS_UNSPECIFIED"));
        var field = result.Value!.Assets[0].Schema!.Fields[0];
        Assert.That(field.Spatial!.Model, Is.EqualTo(SpatialModel.Geography));
        Assert.That(field.Spatial.Crs, Is.Null);
        Assert.That(field.Spatial.Encoding, Is.Null);
        Assert.That(FieldTypeResolver.Resolve(field, TypeMappingOptions.Strict).RuntimeType, Is.Null);
    }

    [TestCase("{}", null, null)]
    [TestCase("{dimensions: XY, algorithm: spherical}", SpatialAxisLayout.XY, "spherical")]
    public void NativeRoundTrip_PreservesAbsentAndExplicitSpatialOptions(string options, SpatialAxisLayout? axes, string? algorithm)
    {
        var native = Load(Field("geography", options));
        var reloaded = Load(new DataContractSerializer().Serialize(native));
        var spatial = reloaded.ToCanonicalContract(SpatialOptions).RequireValue().Assets[0].Schema!.Fields[0].Spatial!;
        Assert.That(spatial.Crs, Is.Null);
        Assert.That(spatial.AxisLayout, Is.EqualTo(axes));
        Assert.That(spatial.Algorithm, Is.EqualTo(algorithm));
    }

    [Test]
    public void Map_ExplicitProviderMatchingSource_RetainsDialectAndServer()
    {
        var native = Load(Field("geography", "{crs: 'OGC:CRS84', encoding: wkb}", "GEOGRAPHY") + """

                    customProperties:
                      - {property: physicalTypeContext, vendor: packata, value: {provider: postgresql, dialect: postgis}}
            servers:
              - {server: source, type: postgresql, host: localhost}
            """);
        var result = native.ToCanonicalContract(SpatialOptions);
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.RequireValue().Assets[0].Schema!.Fields[0].PhysicalTypeContext,
            Is.EqualTo(new PhysicalTypeContext("postgresql", "postgis", "source")));
    }

    [TestCase("")]
    [TestCase("      crs: OGC:CRS84\n")]
    public void Native_extent_round_trip_keeps_dataset_and_property_bounds_separate(string crs)
    {
        var yaml = $$"""
            schema:
              - name: places
                spatialExtent:
                  bbox: [2.5, 49.5, 6.4, 51.6]
            {{crs}}    properties:
                  - name: boundary
                    logicalType: geometry
                    logicalTypeOptions: {crs: 'EPSG:28992', bbox: [12000, 300000, 280000, 620000]}
                  - name: location
                    logicalType: geography
                    logicalTypeOptions: {crs: 'OGC:CRS84', bbox: [0, 10, 1, 15]}
            """;
        var native = Load(yaml);
        var serialized = new DataContractSerializer().Serialize(native);
        foreach (var document in new[] { native, Load(serialized) })
        {
            var mapped = document.ToCanonicalContract(SpatialOptions).RequireValue().Assets[0].Schema!;
            Assert.That(mapped.SpatialExtent!.BoundingBox, Is.EqualTo(new[] { 2.5, 49.5, 6.4, 51.6 }));
            Assert.That(mapped.SpatialExtent.DeclaredCrs, Is.EqualTo(crs.Length == 0 ? null : "OGC:CRS84"));
            Assert.That(mapped.Fields[0].Spatial!.BoundingBox, Is.EqualTo(new[] { 12000d, 300000d, 280000d, 620000d }));
            Assert.That(mapped.Fields[1].Spatial!.BoundingBox, Is.EqualTo(new[] { 0d, 10d, 1d, 15d }));
        }
    }

    [Test]
    public void Wkb_transport_is_mapped_from_the_packata_field_property()
    {
        var yaml = Field("geometry", "{crs: 'EPSG:28992', encoding: wkb}") + """

                    customProperties:
                      - {property: wkbTransport, vendor: packata, value: base64}
            """;
        var native = Load(yaml);
        var roundTrip = Load(new DataContractSerializer().Serialize(native));
        var spatial = roundTrip.ToCanonicalContract(SpatialOptions).RequireValue().Assets[0].Schema!.Fields[0].Spatial!;
        Assert.That(spatial.Encoding, Is.EqualTo(SpatialEncoding.Wkb));
        Assert.That(spatial.TextTransport, Is.EqualTo("base64"));
    }

    private static string Field(string type, string options, string? physicalType = null) => $$"""
        schema:
          - name: places
            properties:
              - name: location
                logicalType: {{type}}
                physicalType: {{(physicalType is null ? "null" : "'" + physicalType + "'")}}
                logicalTypeOptions: {{options}}
                examples: ['{"type":"Point","coordinates":[4.35,50.85]}']
        """;

    private static DataContract Load(string yaml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(yaml));
        return new DataContractFactory().LoadFromStream(stream);
    }
}
