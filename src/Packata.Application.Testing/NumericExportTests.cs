using System.Text.Json;
using NUnit.Framework;
using Packata.Core.Contracts;

namespace Packata.Application.Testing;

public sealed class NumericExportTests
{
    private static DataAsset Asset(string type, string minimum)
        => new("demo", "demo", null, null, AssetKind.Table,
            new([new DataField("x", type, Constraints: [new("minimum", JsonSerializer.Deserialize<JsonElement>(minimum))])]));

    private static string Contract(string type, string key, string number, string otherType = "string") => $$"""
        apiVersion: v3.2.0
        kind: DataContract
        id: demo
        version: 1.0.0
        status: draft
        schema:
          - name: data
            properties:
              - name: x
                logicalType: {{type}}
                logicalTypeOptions: { {{key}}: {{number}} }
              - name: other
                logicalType: {{otherType}}
        """;

    [TestCase("number", "minimum", "1e-400", "NUM001")]
    [TestCase("number", "maximum", "1e400", "NUM001")]
    [TestCase("integer", "minimum", "9223372036854775808", "NUM002")]
    [TestCase("integer", "exclusiveMaximum", "2147483648", "NUM001")]
    public void Comparison_is_unknown_while_validation_fails(string type, string key, string number, string warning)
    {
        var source = ContractDocument.Parse(Contract(type, key, number));
        var prepared = ContractComparisonService.Prepare(source);
        var path = "schema/data/properties/x/logicalTypeOptions/" + key;
        Assert.That(source.Validate().Any(d => d.Code == "NUM005" && d.Severity == MappingSeverity.Error && d.SourcePath == path), Is.True);
        Assert.That(prepared.Valid, Is.True);
        var comparison = ContractComparisonService.Compare(prepared.Input!, prepared.Input!);
        Assert.That(comparison.Outcome, Is.EqualTo(CompatibilityOutcome.Unknown));
        Assert.That(comparison.Diagnostics.Select(d => d.Code), Is.SupersetOf(new[] { warning, "NUM003", "CMP020" }));
        var field = prepared.Input!.Contract!.Assets[0].Schema!.Fields[0];
        Assert.That(JsonSerializer.Serialize(field.ToJsonSchema()[key]), Is.EqualTo(number));
    }

    [Test]
    public void Other_breaking_changes_still_take_precedence()
    {
        var baseline = ContractComparisonService.Prepare(ContractDocument.Parse(Contract("number", "minimum", "1e-400")));
        var candidate = ContractComparisonService.Prepare(ContractDocument.Parse(Contract("number", "minimum", "1e400", "boolean")));
        var comparison = ContractComparisonService.Compare(baseline.Input!, candidate.Input!);
        Assert.That(comparison.Outcome, Is.EqualTo(CompatibilityOutcome.Breaking));
        Assert.That(comparison.Findings.Any(f => f.Classification == CompatibilityClassification.Unknown), Is.True);
    }

    [Test]
    public void Data_package_comparison_retains_numeric_uncertainty()
    {
        const string input = """
            {"name":"demo","resources":[{"name":"r","path":"r.csv","schema":{"fields":[
                {"name":"x","type":"number","constraints":{"minimum":1e-400}}]}}]}
            """;
        var prepared = ContractComparisonService.Prepare(ContractDocument.Parse(input));
        Assert.That(prepared.Valid, Is.True);
        Assert.That(ContractComparisonService.Compare(prepared.Input!, prepared.Input!).Outcome, Is.EqualTo(CompatibilityOutcome.Unknown));
    }

    [Test]
    public void Invalid_document_still_blocks_comparison()
    {
        var source = Contract("number", "minimum", "1e-400").Replace("id: demo", "id: ''");
        var result = ContractComparisonService.Prepare(ContractDocument.Parse(source));
        Assert.That(result.Valid, Is.False);
        Assert.That(result.ValidationDiagnostics.Any(d => d.Code == "ODCSV001"), Is.True);
    }

    [Test]
    public void Schema_validator_accepts_exact_decimal_multiple()
    {
        var field = new DataField("x", "number", Constraints: [new("multipleOf", 0.01m)]);
        var schema = Json.Schema.JsonSchema.FromText(JsonSerializer.Serialize(field.ToJsonSchema()));
        Assert.That(schema.Evaluate(JsonSerializer.SerializeToElement(0.29m)).IsValid, Is.True);
        Assert.That(schema.Evaluate(JsonSerializer.SerializeToElement(0.291m)).IsValid, Is.False);
    }

    [Test]
    public void Semantic_validation_fails_at_the_unsupported_bound()
    {
        const string input = """
            {"name":"demo","resources":[{"name":"r","path":"r.csv","schema":{"fields":[
                {"name":"x","type":"number","constraints":{"minimum":1e-400}}]}}]}
            """;
        var report = Validation.DescriptorValidation.Validate(input, "datapackage", Validation.ValidationLayers.Semantic);
        Assert.That(report.Valid, Is.False);
        Assert.That(report.Diagnostics.Any(d => d.Code == "NUM005" && d.Severity == MappingSeverity.Error
            && d.SourcePath.EndsWith("fields[0].constraints.minimum")), Is.True, string.Join(Environment.NewLine, report.Diagnostics));
    }

    [TestCase("integer", "2147483648")]
    [TestCase("number", "1e-400")]
    [TestCase("number", "0.123456789012345678901234567891")]
    public void Odcs_export_refuses_an_inexact_bound(string type, string minimum)
    {
        var asset = Asset(type, minimum);
        var error = Assert.Throws<InvalidOperationException>(() => InferredDescriptorWriter.Create(asset, "odcs"));
        Assert.That(error!.Message, Does.Contain("NUM006 at x.minimum"));
        var result = InferredDescriptorWriter.Create(asset, "datapackage");
        using var json = JsonDocument.Parse(result.Content);
        var field = json.RootElement.GetProperty("resources")[0].GetProperty("schema").GetProperty("fields")[0];
        Assert.That(field.GetProperty("constraints").GetProperty("minimum").GetRawText(), Is.EqualTo(minimum));
    }

    [Test]
    public void Odcs_enum_preserves_exponent_number_kind()
    {
        var enumeration = JsonSerializer.Deserialize<JsonElement>("[1e2,9007199254740993]");
        var asset = new DataAsset("demo", "demo", null, null, AssetKind.Table,
            new([new DataField("x", "number", Constraints: [new("enum", enumeration)])]));
        var yaml = InferredDescriptorWriter.Create(asset, "odcs").Content;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml));
        var entries = new OpenDataContract.DataContractFactory().LoadFromStream(stream).Schema[0].Properties[0].Enum!;
        Assert.That(ScalarValue.From(entries[0].Value).Kind, Is.EqualTo(ScalarKind.Number), yaml);
        Assert.That(entries[1].Value, Is.EqualTo(9007199254740993L));
    }

    [Test]
    public void Integer_target_warns_when_only_the_bound_kind_changes()
    {
        var result = InferredDescriptorWriter.Create(Asset("integer", "1e2"), "odcs");
        Assert.That(result.Warnings.Any(w => w.Contains("NUM004") && w.Contains("x.minimum")), Is.True);
        Assert.That(result.Content, Does.Contain("minimum: 100"));
    }
}
