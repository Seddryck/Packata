using System.Text.Json;
using NUnit.Framework;
using Packata.Core.Contracts;

namespace Packata.Application.Testing;

public sealed class NumericExportTests
{
    private static DataAsset Asset(string type, string minimum)
        => new("demo", "demo", null, null, AssetKind.Table,
            new([new DataField("x", type, Constraints: [new("minimum", JsonSerializer.Deserialize<JsonElement>(minimum))])]));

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
