using NUnit.Framework;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.OpenDataContract.Mapping;

namespace Packata.Application.Testing;

public sealed class SlaUnitsProfileValidationTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void StrictAndLegacyModesComposeWithSpatialAndPropertyUnits(bool spatial)
    {
        var initial = spatial ? ContractMappingOptions.Default.WithSpatialTypes() : ContractMappingOptions.Default;
        var strict = initial.WithUcumUnits();
        var legacy = initial.WithUcumUnits(sla => sla.AllowLegacyUnits());
        var reverse = ContractMappingOptions.Default.WithUcumUnits(sla => sla.AllowLegacyUnits());
        if (spatial) reverse = reverse.WithSpatialTypes();
        Assert.That(reverse.WithUcumUnits(), Is.EqualTo(legacy));
        Assert.That(legacy, Is.EqualTo(initial with
        { Odcs = initial.Odcs with { EnableUcumUnits = true, AllowLegacySlaUnits = true } }));

        var text = Document("latency", "hours", spatial, propertyUnit: true);
        foreach (var layer in new[] { ValidationLayers.Schema, ValidationLayers.Semantic })
        {
            var rejected = Validate(text, strict, layer);
            Assert.That(rejected.AllowLegacySlaUnits, Is.False);
            Assert.That(rejected.Diagnostics.Single(x => x.Code == "ODCS_SLA_UNIT_POLICY").Message, Does.Contain("'h'"));
            var accepted = Validate(text, legacy, layer);
            Assert.That(accepted.AllowLegacySlaUnits, Is.True);
            Assert.That(accepted.Diagnostics.Single().Code, Is.EqualTo("ODCS_SLA_UNIT_DEPRECATED"));
            Assert.That(accepted.Valid, Is.True, string.Join(", ", accepted.Diagnostics));
        }

        Assert.That(Validate(Document("latency", "hours", spatial), initial, DescriptorValidation.DefaultLayers).Valid, Is.True);
        Assert.That(Validate(Document("latency", "hours", spatial), initial, ValidationLayers.Schema).AllowLegacySlaUnits, Is.Null);
    }

    [TestCase("day", "d")]
    [TestCase("days", "d")]
    [TestCase("y", "a")]
    [TestCase("yr", "a")]
    [TestCase("years", "a")]
    public void RfcAliasesHaveDistinctPolicyAndDeprecationFindings(string unit, string replacement)
    {
        var strict = ContractMappingOptions.Default.WithUcumUnits();
        var legacy = strict.WithUcumUnits(sla => sla.AllowLegacyUnits());
        var document = Document("retention", unit);
        var rejected = Validate(document, strict, ValidationLayers.Schema);
        var accepted = Validate(document, legacy, ValidationLayers.Schema);
        Assert.That(rejected.OfficialSchemaValid, Is.True);
        var rejection = rejected.Diagnostics.Single();
        Assert.That(rejection.Code, Is.EqualTo("ODCS_SLA_UNIT_POLICY"));
        Assert.That(rejection.Severity, Is.EqualTo(MappingSeverity.Error));
        Assert.That(rejection.SourcePath, Is.EqualTo("$/slaProperties/0/unit"));
        Assert.That(rejection.Message, Does.Contain($"'{unit}'").And.Contain($"'{replacement}'"));
        Assert.That(accepted.Valid, Is.True);
        Assert.That(accepted.Diagnostics.Single().Code, Is.EqualTo("ODCS_SLA_UNIT_DEPRECATED"));
        Assert.That(accepted.Diagnostics.Single().Severity, Is.EqualTo(MappingSeverity.Warning));
    }

    [Test]
    public void NativeMillisecondsAndFractionalSecondsCompareEqually()
    {
        var options = ContractMappingOptions.Default.WithUcumUnits();
        var milliseconds = Document("latency", "ms").Replace("\"value\":2", "\"value\":250");
        const string seconds = """
            apiVersion: v3.2.0
            kind: DataContract
            id: observations
            version: 1.0.0
            status: draft
            slaProperties:
              - {property: latency, value: 0.25, unit: s}
            schema:
              - name: observations
                properties:
                  - {name: energy, logicalType: number}
            """;
        var left = ContractDocument.Parse(milliseconds) with { MappingOptions = options };
        var right = ContractDocument.Parse(seconds) with { MappingOptions = options };
        Assert.That(ContractComparisonService.Compare(ContractComparisonService.CreateInput(left),
            ContractComparisonService.CreateInput(right)).IsCompatible, Is.True);
        var sourceUnits = left.Map().RequireValue().Sla!.Latency.Single().ToOdcsDurationProperty("latency");
        Assert.That(sourceUnits.Unit, Is.EqualTo("ms"));
        Assert.That(sourceUnits.Value, Is.EqualTo(250m));
    }

    [TestCase("m")]
    [TestCase("MIN")]
    [TestCase("hR")]
    [TestCase("fortnight")]
    public void AmbiguousAndUnknownCodesFailInBothModes(string code)
    {
        var text = Document("latency", code);
        foreach (var options in new[] { ContractMappingOptions.Default.WithUcumUnits(),
                     ContractMappingOptions.Default.WithUcumUnits(sla => sla.AllowLegacyUnits()) })
        {
            var report = Validate(text, options, ValidationLayers.Schema);
            Assert.That(report.Valid, Is.False);
            Assert.That(report.OfficialSchemaValid, Is.True);
            Assert.That(report.Diagnostics.Single().SourcePath, Is.EqualTo("$/slaProperties/0/unit"));
        }
    }

    [TestCase("availability", "%")]
    [TestCase("availability", null)]
    [TestCase("custom", "EUR")]
    [TestCase("custom", "MW")]
    [TestCase("custom", "requests per batch")]
    public void NonTemporalMetricsKeepTheirExistingRules(string metric, string? unit)
    {
        var report = Validate(Document(metric, unit), ContractMappingOptions.Default.WithUcumUnits(), DescriptorValidation.DefaultLayers);
        Assert.That(report.Valid, Is.True, string.Join(", ", report.Diagnostics));
    }

    [Test]
    public void ExistingMissingUnitRulesArePreserved()
    {
        var options = ContractMappingOptions.Default.WithUcumUnits();
        var text = Document("latency", null);
        Assert.That(Validate(text, options, ValidationLayers.Schema).Valid, Is.True);
        Assert.That(Validate(text, options, ValidationLayers.Semantic).Diagnostics.Select(x => x.Code), Does.Contain("ODCS005"));
    }

    private static DescriptorValidationReport Validate(string text, ContractMappingOptions options, ValidationLayers layer)
        => DescriptorValidation.Validate(text, "odcs", layer, null, default, options);

    private static string Document(string metric, string? token, bool spatial = false, bool propertyUnit = false)
    {
        var unit = token is null ? "" : ",\"unit\":" + System.Text.Json.JsonSerializer.Serialize(token);
        var field = spatial ? """{"name":"place","logicalType":"geography","logicalTypeOptions":{"crs":"OGC:CRS84"}},""" : "";
        field += propertyUnit ? """{"name":"energy","logicalType":"number","unit":"kW.h"}""" : """{"name":"energy","logicalType":"number"}""";
        return $$"""
            {"apiVersion":"v3.2.0","kind":"DataContract","id":"observations","version":"1.0.0","status":"draft",
             "slaProperties":[{"property":"{{metric}}","value":2{{unit}}}],
             "schema":[{"name":"observations","properties":[{{field}}]}]}
            """;
    }
}
