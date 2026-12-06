using NUnit.Framework;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.OpenDataContract.Mapping;

namespace Packata.Application.Testing;

public sealed class SlaSemanticsProfileValidationTests
{
    private static readonly ContractMappingOptions Semantics = ContractMappingOptions.Default.WithSlaSemantics();

    [TestCase("orders.event_ts, orders.loaded_at", null)]
    [TestCase("orders.event_ts", "orders.loaded_at")]
    [TestCase("orders.event_ts, orders.loaded_at", "orders.loaded_at")]
    public void BothLatencyFormsHaveEquivalentSemanticsAndPreserveSpelling(string element, string? availability)
    {
        var text = Document("latency", element, availability is null ? "" : ",\"availabilityElement\":\"" + availability + "\"");
        var options = Semantics.WithUcumUnits().WithSpatialTypes();
        Assert.That(options, Is.EqualTo(ContractMappingOptions.Default.WithSpatialTypes().WithUcumUnits().WithSlaSemantics()));
        Assert.That(Semantics.Odcs.EnableUcumUnits, Is.False);
        var validation = Validate(text, options);
        Assert.That(validation.Valid, Is.True, string.Join("\n", validation.Diagnostics));
        Assert.That(validation.Extensions, Has.Count.EqualTo(3));

        var mapped = (ContractDocument.Parse(text) with { MappingOptions = options }).Map().RequireValue();
        var latency = mapped.Sla!.Latency.Single();
        Assert.That(latency.TemporalSemantics!.EventTime!.Reference, Is.EqualTo(new ElementReference("orders", "event_ts")));
        Assert.That(latency.TemporalSemantics.AvailabilityTime!.Reference, Is.EqualTo(new ElementReference("orders", "loaded_at")));
        var original = latency.ToOdcsDurationProperty("latency");
        Assert.That(original.Element, Is.EqualTo(element));
        Assert.That(original.AvailabilityElement, Is.EqualTo(availability));

        var canonical = (latency with { DeclaredElements = null }).ToOdcsDurationProperty("latency");
        Assert.That(canonical.Element, Is.EqualTo("orders.event_ts"));
        Assert.That(canonical.AvailabilityElement, Is.EqualTo("orders.loaded_at"));

        var equivalent = (ContractDocument.Parse(Document("latency", "orders.event_ts,orders.loaded_at")) with { MappingOptions = options })
            .Map().RequireValue();
        Assert.That(ContractCompatibility.Compare(mapped, equivalent).IsCompatible, Is.True);
    }

    [TestCase("latency", "orders.event_ts,,orders.loaded_at", "", "/element")]
    [TestCase("latency", "orders.event_ts,orders.loaded_at,orders.order_date", "", "/element")]
    [TestCase("latency", "orders.event_ts,orders.loaded_at", ",\"availabilityElement\":\"orders.event_ts\"", "/availabilityElement")]
    [TestCase("latency", "orders.event_ts", ",\"availabilityElement\":\"orders.missing\"", "/availabilityElement")]
    [TestCase("latency", "orders.event_ts", ",\"availabilityElement\":\"orders.order_date\"", "/availabilityElement")]
    [TestCase("latency", "orders.event_ts", ",\"availabilityElement\":\"orders.event_ts\"", "/availabilityElement")]
    [TestCase("latency", "orders.event_ts", ",\"availabilityElement\":\"\"", "/availabilityElement")]
    [TestCase("freshness", null, "", "/element")]
    [TestCase("fr", "orders.unknown", "", "/element")]
    [TestCase("fr", "orders.label", "", "/element")]
    [TestCase("fr", "other.event_ts", "", "/element")]
    [TestCase("fr", "orders.event_ts", ",\"availabilityElement\":\"orders.loaded_at\"", "/availabilityElement")]
    public void InvalidBindingsHaveFieldSpecificDiagnostics(string property, string? element, string suffix, string member)
    {
        var report = Validate(Document(property, element, suffix), Semantics, ValidationLayers.Semantic);
        Assert.That(report.Valid, Is.False);
        var diagnostic = report.Diagnostics.Single(item => item.Code == "ODCS_SLA_SEMANTICS");
        Assert.That(diagnostic.SourcePath, Does.EndWith(member));
        Assert.That(diagnostic.Severity, Is.EqualTo(MappingSeverity.Error));
    }

    [Test]
    public void TheExperimentalFieldAndFreshnessAliasAreOptIn()
    {
        var ordinary = ContractMappingOptions.Default;
        var explicitPair = Document("latency", "orders.event_ts", ",\"availabilityElement\":\"orders.loaded_at\"");
        Assert.That(Validate(explicitPair, ordinary, ValidationLayers.Schema).Valid, Is.False);
        Assert.That(Validate(explicitPair, Semantics, ValidationLayers.Schema).Valid, Is.True);
        var freshness = Document("fr", "orders.order_date");
        Assert.That(ContractDocument.Parse(freshness).Map().RequireValue().Sla, Is.Null);
        Assert.That((ContractDocument.Parse(freshness) with { MappingOptions = Semantics }).Map().RequireValue()
            .Sla!.Freshness.Single().TemporalSemantics!.EventTime!.IsDate, Is.True);

        const string dataPackage = """{"name":"orders","resources":[{"name":"orders","path":"orders.csv"}]}""";
        var disabled = Validate(dataPackage, ordinary, format: "datapackage");
        var enabled = Validate(dataPackage, Semantics, format: "datapackage");
        Assert.That(enabled.Valid, Is.EqualTo(disabled.Valid));
        Assert.That(enabled.Profile, Is.EqualTo(disabled.Profile));
        Assert.That(enabled.Diagnostics, Is.EqualTo(disabled.Diagnostics));
    }

    private static DescriptorValidationReport Validate(string text, ContractMappingOptions options,
        ValidationLayers layers = DescriptorValidation.DefaultLayers, string format = "odcs")
        => DescriptorValidation.Validate(text, format, layers, null, default, options);

    private static string Document(string property, string? element, string suffix = "")
    {
        var field = element is null ? "" : ",\"element\":" + System.Text.Json.JsonSerializer.Serialize(element);
        return $$"""
            {"apiVersion":"v3.2.0","kind":"DataContract","id":"orders","version":"1.0.0","status":"draft",
             "slaProperties":[{"property":"{{property}}","value":30,"unit":"min"{{field}}{{suffix}}}],
             "schema":[{"name":"orders","properties":[{"name":"event_ts","logicalType":"timestamp"},
             {"name":"loaded_at","logicalType":"timestamp"},{"name":"order_date","logicalType":"date"},
             {"name":"label","logicalType":"string"}]}]}
            """;
    }
}
