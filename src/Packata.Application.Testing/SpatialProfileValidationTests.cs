using System.Text.Json.Nodes;
using NUnit.Framework;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.OpenDataContract.Mapping;

namespace Packata.Application.Testing;

public sealed class SpatialProfileValidationTests
{
    private static readonly ContractMappingOptions SpatialOptions = ContractMappingOptions.Default with
    { Odcs = new() { EnableSpatialRfc0048 = true } };

    [TestCase("geometry", "{\"crs\":\"EPSG:4326\",\"subType\":\"Point\",\"encoding\":\"geojson\"}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\"}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"dimensions\":\"XYZ\",\"bbox\":[0,0,0,1,1,1],\"epoch\":2024.5,\"algorithm\":\"karney\",\"orientation\":\"counterclockwise\"}")]
    public void ProposedSpatialProfile_IsExplicitAndDoesNotWeakenStandardSchema(string type, string options)
    {
        var text = Document(type, options);
        var standard = DescriptorValidation.Validate(text, "odcs");
        Assert.That(standard.Valid, Is.False);
        Assert.That(standard.Profile!.Uri, Is.EqualTo(DescriptorProfiles.OdcsUri));
        var extended = Validate(text);
        Assert.That(extended.Valid, Is.True, string.Join("; ", extended.Diagnostics));
        Assert.That(extended.Profile!.Uri, Is.EqualTo(DescriptorProfiles.OdcsSpatialRfc0048Uri));
        Assert.That(DescriptorValidation.Validate(text, "odcs").Valid, Is.False);
        var mapped = (ContractDocument.Parse(text) with { MappingOptions = SpatialOptions }).Map();
        Assert.That(mapped.Diagnostics, Is.Empty);
        Assert.That(mapped.RequireValue().Assets[0].Schema!.Fields[0].Spatial, Is.Not.Null);
    }

    [TestCase("v3.2.0-20260828")]
    [TestCase("v3.2.0-20260908")]
    [TestCase("v3.2.0-20261029")]
    [TestCase("v3.2.0-20261117")]
    public void SpatialProfile_AppliesToTheSelectedRevision(string revision)
    {
        var text = Document("geography", """{"crs":"OGC:CRS84"}""");
        var result = DescriptorValidation.Validate(text, "odcs", ValidationLayers.Schema, null, default, SpatialOptions, revision);

        Assert.That(result.Valid, Is.True, string.Join("; ", result.Diagnostics));
        Assert.That(result.Profile!.SchemaRevision, Is.EqualTo(revision));
        Assert.That(result.Profile.Uri, Is.EqualTo(DescriptorProfiles.OdcsSpatialRfc0048Uri));

        var root = JsonNode.Parse(text)!;
        root["schema"]![0]!["relationships"] = JsonNode.Parse("""
            [{"from":"places.location","to":"places.location","type":"custom"}]
            """);
        var customType = DescriptorValidation.Validate(root.ToJsonString(), "odcs", ValidationLayers.Schema, null, default, SpatialOptions, revision);
        Assert.That(customType.Valid, Is.EqualTo(revision == "v3.2.0-20261117"), string.Join("; ", customType.Diagnostics));
    }

    [TestCase("geometry", "{}")]
    [TestCase("geometry", "{\"crs\":\"EPSG:4326\",\"algorithm\":\"karney\"}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"dimensions\":5}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"dimensions\":\"3\"}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"subType\":\"Feature\"}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"subType\":[]}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"subType\":[\"Polygon\",\"Polygon\"]}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"subType\":[\"Polygon\",\"Feature\"]}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"encoding\":\"topojson\"}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"bbox\":[0,0,1]}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"dimensions\":\"XYZM\",\"bbox\":[0,0,1,1]}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"epoch\":\"2024.5\"}")]
    [TestCase("geography", "{\"crs\":\"OGC:CRS84\",\"unknownOption\":true}")]
    [TestCase("integer", "{\"encoding\":\"geojson\"}")]
    public void ExtendedSchema_RejectsMalformedSpatialOptionsAndUnrelatedExtensions(string type, string options)
    {
        var result = Validate(Document(type, options));
        Assert.That(result.Valid, Is.False);
        Assert.That(result.Layers[0].State, Is.EqualTo(ValidationState.Failed));
    }

    [TestCase("XY")]
    [TestCase("XYZ")]
    [TestCase("XYM")]
    [TestCase("XYZM")]
    public void ExplicitAxesSurviveJsonMapping(string layout)
    {
        var text = Document("geography", $$"""{"crs":"OGC:CRS84","dimensions":"{{layout}}"}""");
        Assert.That(Validate(text).Valid, Is.True);
        var mapped = (ContractDocument.Parse(text) with { MappingOptions = SpatialOptions }).Map();
        Assert.That(mapped.RequireValue().Assets[0].Schema!.Fields[0].Spatial!.AxisLayout,
            Is.EqualTo(Enum.Parse<SpatialAxisLayout>(layout)));
    }

    [TestCase("geometry", "EPSG:28992")]
    [TestCase("geography", "OGC:CRS84")]
    [TestCase("geography", "urn:ogc:def:crs:OGC::CRS84")]
    [TestCase("geometry", """{"type":"ProjectedCRS","name":"local"}""")]
    public void SpatialCrsAcceptsDraftLocators(string type, string crs)
    {
        var root = JsonNode.Parse(Document(type, "{}"))!;
        var field = root["schema"]![0]!["properties"]![0]!;
        field["physicalType"] = type.ToUpperInvariant();
        field["logicalTypeOptions"]!["crs"] = crs;
        Assert.That(Validate(root.ToJsonString()).Valid, Is.True);
    }

    [TestCase(null, "SPATIAL_CRS_REQUIRED")]
    [TestCase("EPSG:", "SPATIAL_CRS_MALFORMED")]
    [TestCase("{bad}", "SPATIAL_CRS_MALFORMED")]
    [TestCase("srid:4326", "SPATIAL_CRS_UNSUPPORTED")]
    [TestCase("projjson:{}", "SPATIAL_CRS_UNSUPPORTED")]
    public void NestedSpatialCrsErrorsAreActionableInBothLayers(string? crs, string code)
    {
        var root = JsonNode.Parse(Document("object", "{}"))!;
        var field = root["schema"]![0]!["properties"]![0]!;
        field.AsObject().Remove("logicalTypeOptions");
        var nested = new JsonObject { ["name"] = "location", ["logicalType"] = "geography", ["physicalType"] = "GEOGRAPHY" };
        if (crs is not null) nested["logicalTypeOptions"] = new JsonObject { ["crs"] = crs };
        field["properties"] = new JsonArray(nested);
        foreach (var layer in new[] { ValidationLayers.Schema, ValidationLayers.Semantic })
        {
            var report = Validate(root.ToJsonString(), layer);
            Assert.That(report.Valid, Is.False);
            Assert.That(report.Diagnostics.Any(d => d.Code == code && d.SourcePath.EndsWith("/logicalTypeOptions/crs", StringComparison.Ordinal)), Is.True);
        }
    }

    [TestCase(ValidationLayers.Schema)]
    [TestCase(ValidationLayers.Semantic)]
    public void NumericDimensionsProvideMigrationGuidance(ValidationLayers layer)
    {
        var report = Validate(Document("geography", """{"crs":"OGC:CRS84","dimensions":3}"""), layer);
        Assert.That(report.Valid, Is.False);
        Assert.That(report.Diagnostics.Select(item => item.Message), Has.Some.Contains("choose XYZ (elevation) or XYM (measure)"));
    }

    [Test]
    public void SemanticOnlyValidation_RespectsTheSameOptInAndReportsInvalidOptions()
    {
        var text = Document("geometry", "{}");
        var result = Validate(text, ValidationLayers.Semantic);
        Assert.That(result.Valid, Is.False);
        Assert.That(result.Diagnostics.Any(d => d.Code == "SPATIAL_CRS_REQUIRED"), Is.True);
        var standard = DescriptorValidation.Validate(Document("geography", "{}"), "odcs", ValidationLayers.Semantic);
        Assert.That(standard.Valid, Is.False);
    }

    private static DescriptorValidationReport Validate(string text, ValidationLayers layers = DescriptorValidation.DefaultLayers)
        => DescriptorValidation.Validate(text, "odcs", layers, null, default, SpatialOptions);

    private static string Document(string type, string options)
    {
        var root = JsonNode.Parse("""
            {"apiVersion":"v3.2.0","kind":"DataContract","id":"places","version":"1.0.0","status":"draft",
             "schema":[{"name":"places","properties":[{"name":"location"}]}]}
            """)!;
        var field = root["schema"]![0]!["properties"]![0]!;
        field["logicalType"] = type;
        field["logicalTypeOptions"] = JsonNode.Parse(options);
        return root.ToJsonString();
    }
}
