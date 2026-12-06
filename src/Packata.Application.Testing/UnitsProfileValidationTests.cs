using NUnit.Framework;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.DataPackage.Mapping;

namespace Packata.Application.Testing;

public sealed class UnitsProfileValidationTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void ProfilesCompose(bool spatial, bool units)
    {
        var options = ContractMappingOptions.Default with
        { Odcs = new() { EnableSpatialRfc0048 = spatial, EnableUcumUnits = units } };
        foreach (var (usesSpatial, usesUnits) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            var fields = usesSpatial ? """{"name":"place","logicalType":"geography","logicalTypeOptions":{"crs":"OGC:CRS84"}},""" : "";
            fields += usesUnits ? """{"name":"reading","logicalType":"number","unit":"kW.h"}""" : """{"name":"reading","logicalType":"number"}""";
            var report = Validate(Document(fields), options);
            Assert.That(report.Valid, Is.EqualTo((spatial || !usesSpatial) && (units || !usesUnits)),
                string.Join(", ", report.Diagnostics));
            Assert.That(report.OfficialSchemaValid, Is.EqualTo(!usesSpatial && !usesUnits));
            Assert.That(report.BaseProfile?.Uri, Is.EqualTo(report.SchemaRevision?.SourceUrl));
            var expected = new List<string>();
            if (spatial) expected.Add(DescriptorProfiles.OdcsSpatialRfc0048Uri);
            if (units) expected.Add(DescriptorProfiles.OdcsUnitsRfc0069Uri);
            Assert.That(report.Extensions.Select(extension => extension.Uri), Is.EqualTo(expected));
            if (spatial)
            {
                var extension = report.Extensions.Single(item => item.Uri == DescriptorProfiles.OdcsSpatialRfc0048Uri);
                Assert.That(extension.Id, Is.EqualTo("odcs-spatial-rfc0048"));
                Assert.That(extension.Status, Is.EqualTo("experimental"));
                Assert.That(extension.UpstreamRevision, Is.EqualTo("8a4be1b6c52bd8f8b47ef71ef2aa53bc3aa6796d"));
                Assert.That(extension.UpstreamUrl, Is.EqualTo("https://github.com/bitol-io/tsc/blob/8a4be1b6c52bd8f8b47ef71ef2aa53bc3aa6796d/rfcs/0048-geometry-geography.md"));
            }
        }
    }

    [Test]
    public void FluentConfigurationPreservesUnrelatedOptions()
    {
        var initial = ContractMappingOptions.Default with
        {
            DataPackage = new() { DefaultValue = DataPackageBindingOverride.FromProperty("customDefault") }
        };
        var declarative = initial with { Odcs = initial.Odcs with { EnableSpatialRfc0048 = true, EnableUcumUnits = true } };
        Assert.That(initial.WithSpatialTypes().WithUcumUnits().WithUcumUnits(), Is.EqualTo(declarative));
        Assert.That(initial.WithUcumUnits().WithSpatialTypes().WithSpatialTypes(), Is.EqualTo(declarative));
    }

    [TestCase("kW.h")]
    [TestCase("EUR")]
    [TestCase("people per household")]
    [TestCase("MW")]
    [TestCase("mW")]
    [TestCase("")]
    public void NestedUnitsPreserveExactSpellingAndType(string unit)
    {
        var child = $$"""{"name":"reading","logicalType":"number","unit":{{System.Text.Json.JsonSerializer.Serialize(unit)}}}""";
        var text = Document($$"""{"name":"group","logicalType":"object","properties":[{{child}}]}""");
        var options = ContractMappingOptions.Default.WithUcumUnits();
        Assert.That(Validate(text, options).Valid, Is.True);
        var document = ContractDocument.Parse(text) with { MappingOptions = options };
        var native = (Packata.OpenDataContract.DataContract)document.NativeDocument;
        var field = document.Map().RequireValue().Assets[0].Schema!.Fields[0].Children[0];
        Assert.Multiple(() =>
        {
            Assert.That(native.Schema[0].Properties[0].Properties[0].Unit, Is.EqualTo(unit));
            Assert.That(field.Unit, Is.EqualTo(unit));
            Assert.That(field.LogicalType, Is.EqualTo("number"));
            Assert.That(field.ToJsonSchema()["x-packata-unit"], Is.EqualTo(unit));
        });
    }

    [TestCase("20")]
    [TestCase("null")]
    [TestCase("true")]
    [TestCase("{}")]
    public void UnitMustBeAStringInEitherValidationLayer(string value)
    {
        var text = Document($$"""{"name":"reading","logicalType":"number","unit":{{value}}}""");
        var options = ContractMappingOptions.Default.WithUcumUnits();
        Assert.That(Validate(text, options, ValidationLayers.Schema).Valid, Is.False);
        Assert.That(Validate(text, options, ValidationLayers.Semantic).Diagnostics.Select(x => x.Code), Does.Contain("SEM_UNIT"));
    }

    private static DescriptorValidationReport Validate(string text, ContractMappingOptions options,
        ValidationLayers layers = DescriptorValidation.DefaultLayers)
        => DescriptorValidation.Validate(text, "odcs", layers, null, default, options);

    private static string Document(string fields) => $$"""
        {"apiVersion":"v3.2.0","kind":"DataContract","id":"observations","version":"1.0.0","status":"draft",
         "schema":[{"name":"observations","properties":[{{fields}}]}]}
        """;
}
