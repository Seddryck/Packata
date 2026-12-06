using System.Text.Json;
using NUnit.Framework;
using Packata.Application.Validation;
using Packata.Core.Contracts;

namespace Packata.Application.Testing;

public sealed class SpatialExtentValidationTests
{
    private static readonly ContractMappingOptions Spatial = ContractMappingOptions.Default.WithSpatialTypes();

    [TestCase(null)]
    [TestCase("OGC:CRS84")]
    [TestCase("urn:ogc:def:crs:OGC::CRS84")]
    public void Spatial_extent_maps_default_or_exact_explicit_crs(string? declaredCrs)
    {
        var extent = new System.Text.Json.Nodes.JsonObject
        {
            ["bbox"] = System.Text.Json.Nodes.JsonNode.Parse("[2.5,49.5,6.4,51.6]")
        };
        if (declaredCrs is not null) extent["crs"] = declaredCrs;
        var text = Document($$""","spatialExtent":{{extent}}""");
        var report = Validate(text, Spatial);
        Assert.That(report.Valid, Is.True, string.Join("\n", report.Diagnostics));
        Assert.That(report.OfficialSchemaValid, Is.False);
        var schema = (ContractDocument.Parse(text) with { MappingOptions = Spatial }).Map().RequireValue().Assets[0].Schema!;
        var mappedExtent = schema.SpatialExtent!;
        Assert.That(mappedExtent.BoundingBox, Is.EqualTo(new[] { 2.5, 49.5, 6.4, 51.6 }));
        Assert.That(mappedExtent.DeclaredCrs, Is.EqualTo(declaredCrs));
        Assert.That(mappedExtent.CrsDefaulted, Is.EqualTo(declaredCrs is null));
        Assert.That(mappedExtent.Crs, Is.EqualTo(declaredCrs ?? "OGC:CRS84"));
    }

    [TestCase("null", "object")]
    [TestCase("""{"crs":"OGC:CRS84"}""", "four finite numbers")]
    [TestCase("""{"bbox":[2,49,6]}""", "four finite numbers")]
    [TestCase("""{"bbox":[2,49,0,6,51,9]}""", "four finite numbers")]
    [TestCase("""{"bbox":[2,"49",6,51]}""", "four finite numbers")]
    [TestCase("""{"bbox":[2,49,6,1e400]}""", "finite numbers")]
    [TestCase("""{"bbox":[170,-10,-170,10]}""", "Antimeridian")]
    [TestCase("""{"bbox":[2,95,6,100]}""", "OGC:CRS84")]
    [TestCase("""{"bbox":[95,2,100,6],"crs":"EPSG:4326"}""", "EPSG:4326")]
    [TestCase("""{"bbox":[2,49,6,51],"crs":null}""", "non-empty string")]
    [TestCase("""{"bbox":[2,49,6,51],"crs":"srid:4326"}""", "authority code")]
    [TestCase("""{"bbox":[2,49,6,51],"extra":true}""", "only bbox and crs")]
    public void Spatial_extent_diagnostics_are_available_in_both_layers(string extent, string message)
    {
        var text = Document($$""","spatialExtent":{{extent}}""");
        foreach (var layer in new[] { ValidationLayers.Schema, ValidationLayers.Semantic })
        {
            var report = Validate(text, Spatial, layer);
            Assert.That(report.Valid, Is.False);
            Assert.That(report.Diagnostics.Any(d => d.Code == "SPATIAL_EXTENT" && d.Message.Contains(message, StringComparison.Ordinal)),
                Is.True, string.Join("\n", report.Diagnostics));
        }
    }

    [Test]
    public void Spatial_extent_is_opt_in_and_remains_absent_in_other_contracts()
    {
        var text = Document(""","spatialExtent":{"bbox":[2,49,6,51]}""");
        Assert.That(Validate(text, ContractMappingOptions.Default).Valid, Is.False);
        Assert.That(Validate(text, ContractMappingOptions.Default, ValidationLayers.Semantic).Diagnostics.Select(d => d.Code),
            Does.Contain("SPATIAL_EXTENT"));
        var ordinary = ContractDocument.Parse(Document(""));
        var dataPackage = ContractDocument.Parse("""{"name":"test","resources":[{"name":"places","path":"places.csv","schema":{"fields":[{"name":"label","type":"string"}]}}]}""");
        foreach (var document in new[] { ordinary, dataPackage })
            Assert.That((document with { MappingOptions = Spatial }).Map().RequireValue().Assets[0].Schema!.SpatialExtent, Is.Null);
    }

    [TestCase(null)]
    [TestCase("EPSG:28992")]
    public async Task Exports_preserve_extent_annotation_or_diagnose_loss(string? crs)
    {
        var extent = crs is null ? """{"bbox":[2,49,6,51]}""" : $$"""{"bbox":[2,49,6,51],"crs":"{{crs}}"}""";
        var document = ContractDocument.Parse(Document($$""","spatialExtent":{{extent}}""")) with { MappingOptions = Spatial };
        var json = await SchemaDocumentService.ExportAsync(document, new("json-schema", "areas"));
        Assert.That(json.IsSuccessful, Is.True);
        using var schema = JsonDocument.Parse(json.Content!);
        var annotation = schema.RootElement.GetProperty("x-packata-spatialExtent");
        Assert.That(annotation.GetProperty("bbox").GetArrayLength(), Is.EqualTo(4));
        Assert.That(annotation.TryGetProperty("crs", out var declared), Is.EqualTo(crs is not null));
        if (crs is not null) Assert.That(declared.GetString(), Is.EqualTo(crs));
        foreach (var target in new[] { "avro", "arrow-ipc" })
        {
            var export = await SchemaDocumentService.ExportAsync(document, new(target, "areas"));
            Assert.That(export.IsSuccessful, Is.True);
            Assert.That(export.Diagnostics.Any(d => d.Code == "SPATIAL_EXTENT_EXPORT" && d.Severity == MappingSeverity.Warning), Is.True);
        }
    }

    private static DescriptorValidationReport Validate(string text, ContractMappingOptions options,
        ValidationLayers layers = DescriptorValidation.DefaultLayers)
        => DescriptorValidation.Validate(text, "odcs", layers, null, default, options);

    private static string Document(string spatialExtent) => $$"""
        {"apiVersion":"v3.2.0","kind":"DataContract","id":"places","version":"1.0.0","status":"draft",
         "schema":[{"name":"areas","properties":[{"name":"label","logicalType":"string"}]{{spatialExtent}}}]}
        """;
}
