using System.Text.Json;
using NUnit.Framework;
using Packata.Core.Contracts;

namespace Packata.Core.Testing.Contracts;

public sealed class JsonSchemaInferenceTests
{
    [Test]
    public void Invalid_enum_reports_the_export_location()
    {
        var field = new DataField("x", "number", Constraints: [new("enum", Array.Empty<int>())]);
        var error = Assert.Throws<JsonSchemaConversionException>(() => field.ToJsonSchema());
        Assert.That(error!.Message, Does.Contain("NUM006").And.Contain("enum").And.Contain("'x'"));
    }

    [Test]
    public void Only_field_annotations_are_exported_and_absent_examples_stay_absent()
    {
        using var source = JsonDocument.Parse("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema#","type":"object","examples":[{}],"default":{},
             "properties":{"x":{"type":"number","default":1e400}}}
            """);
        var result = JsonSchemaInference.Infer(source.RootElement);
        Assert.That(result.Diagnostics.Select(d => d.SourcePath), Does.Contain("$/examples").And.Contain("$/default"));
        var field = result.Contract.Assets.Single().Schema!.Fields.Single();
        var output = JsonSerializer.SerializeToElement(field.ToJsonSchema());
        Assert.That(output.GetProperty("default").GetRawText(), Is.EqualTo("1e400"));
        Assert.That(output.TryGetProperty("examples", out _), Is.False);
    }

    [Test]
    public void Numeric_tokens_survive_inference_and_export()
    {
        const string input = """
            {"type":"object","properties":{"x":{"type":"number","minimum":-0,"multipleOf":1e-400,
             "maximum":1e400,"default":9007199254740993.0,"examples":[0.29,"0.29",null,9223372036854775808]}}}
            """;
        using var source = JsonDocument.Parse(input);
        var result = JsonSchemaInference.Infer(source.RootElement);
        Assert.That(result.Diagnostics.Any(d => d.Code == "NUM001" && d.SourcePath.EndsWith("/multipleOf")), Is.True);
        Assert.That(result.Diagnostics.Any(d => d.Code == "NUM002" && d.SourcePath.EndsWith("/examples/3")), Is.True);
        var field = result.Contract.Assets.Single().Schema!.Fields.Single();
        var output = JsonSerializer.SerializeToElement(field.ToJsonSchema());
        foreach (var member in source.RootElement.GetProperty("properties").GetProperty("x").EnumerateObject())
            Assert.That(output.GetProperty(member.Name).GetRawText(), Is.EqualTo(member.Value.GetRawText()));
    }

    [Test]
    public void Diff_keeps_distinct_extreme_bounds_and_equal_snapshots()
    {
        static DataContract Contract(string bound)
        {
            var json = """{"type":"object","properties":{"amount":{"type":"number","minimum":""" + bound + "}}}";
            using var document = JsonDocument.Parse(json);
            return JsonSchemaInference.Infer(document.RootElement).Contract;
        }

        var original = Contract("1e-400");
        Assert.That(original.Diff(Contract("1e-400")).Changes, Is.Empty);
        Assert.That(original.Diff(Contract("2e-400")).Changes, Is.Not.Empty);
        Assert.That(original.Diff(Contract("0")).Changes, Is.Not.Empty);
    }

    [TestCase("\"0.01\"")]
    [TestCase("0e400")]
    [TestCase("-1e-400")]
    public void MultipleOf_must_be_strictly_positive(string literal)
    {
        var field = new DataField("x", "number", Constraints: [new("multipleOf", JsonSerializer.Deserialize<JsonElement>(literal))]);
        Assert.Throws<JsonSchemaConversionException>(() => field.ToJsonSchema());
    }

    [Test]
    public void Nonfinite_numbers_fail_before_writing_json()
    {
        var field = new DataField("x", "number", Constraints: [new("minimum", double.PositiveInfinity)]);
        Assert.That(Assert.Throws<JsonSchemaConversionException>(() => field.ToJsonSchema())!.Message, Does.Contain("NUM007 at x.minimum"));
    }

    [Test]
    public void Infer_ExportedSubsetRoundTripsNestedFieldsAndIndependentNullability()
    {
        var id = new DataField("id", "integer", Required: true, Nullable: true, Constraints: [new("minimum", 1)]);
        var code = new DataField("code", "string", Required: true, Constraints:
            [new("minLength", 2), new("pattern", "^[A-Z]+$"), new("enum", new[] { "US", "BE" })]);
        var rows = new DataField("rows", "array", Items: new("item", "object", Children: [code]),
            Constraints: [new("maxItems", 10)]);
        var date = new DataField("date", "date");
        var asset = new DataAsset("records", "Records", null, "Record description", AssetKind.Table,
            new([id, rows, date], AllowAdditionalProperties: false));
        using var stream = new MemoryStream();
        asset.ToJsonSchema().Serialize(stream);
        using var document = JsonDocument.Parse(stream.ToArray());

        var result = JsonSchemaInference.Infer(document.RootElement, "records");
        Assert.That(result.Diagnostics, Is.Empty);
        var inferred = result.Contract.Assets.Single();
        var fields = inferred.Schema!.Fields;
        Assert.Multiple(() =>
        {
            Assert.That(fields[0].Required, Is.True);
            Assert.That(fields[0].Nullable, Is.True);
            Assert.That(fields[2].Required, Is.False);
            Assert.That(fields[2].Nullable, Is.False);
            Assert.That(fields[1].Items!.Children.Single().Required, Is.True);
            Assert.That(inferred.Schema.AllowAdditionalProperties, Is.False);
            Assert.That(JsonSerializer.Serialize(inferred.ToJsonSchema()), Is.EqualTo(JsonSerializer.Serialize(asset.ToJsonSchema())));
        });
    }

    [Test]
    public void Infer_UsesItemFieldsForArrayOfObjectsAndReportsShapeLoss()
    {
        using var json = JsonDocument.Parse("""
            {"type":"array","minItems":1,"items":{"title":"Orders","type":"object",
              "properties":{"flag":{"type":["null","boolean"]}}}}
            """);
        var result = JsonSchemaInference.Infer(json.RootElement);
        Assert.That(result.IsSuccessful, Is.True);
        Assert.That(result.Contract.Assets.Single().Name, Is.EqualTo("Orders"));
        Assert.That(result.Contract.Assets.Single().Schema!.Fields.Single().Nullable, Is.True);
        Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.SourcePath), Is.EqualTo(new[] { "$/minItems", "$" }));
    }

    [TestCase("""{"type":"object","anyOf":[]}""", "$/anyOf")]
    [TestCase("""{"type":"object","properties":{"a/b~c":{"$ref":"https://example.invalid/schema"}}}""", "$/properties/a~1b~0c/$ref")]
    [TestCase("""{"type":"object","properties":{"x":{"$ref":"#/$defs/x"}}}""", "$/properties/x/$ref")]
    [TestCase("""{"type":"object","properties":{"x":{"type":["integer","string"]}}}""", "$/properties/x/type")]
    [TestCase("""{"type":"object","properties":{"x":{"enum":[1]}}}""", "$/properties/x/type")]
    [TestCase("""{"type":"array","items":[{"type":"object"}]}""", "$/items")]
    [TestCase("""{"type":"object","required":["x"]}""", "$/required")]
    [TestCase("""{"type":"object","properties":{"x":{"type":"string","maxLength":-1}}}""", "$/properties/x/maxLength")]
    [TestCase("""{"$schema":42,"type":"object"}""", "$/$schema")]
    [TestCase("""{"type":"object","properties":{"x":{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"number"}}}""", "$/properties/x/$schema")]
    [TestCase("""{"$schema":"http://json-schema.org/draft-07/schema#","type":"object"}""", "$/$schema")]
    public void Infer_RejectsUnsupportedOrInvalidDeclarations(string input, string path)
    {
        using var json = JsonDocument.Parse(input);
        var result = JsonSchemaInference.Infer(json.RootElement);
        Assert.That(result.IsSuccessful, Is.False);
        Assert.That(result.Diagnostics.Last().SourcePath, Is.EqualTo(path));
        Assert.That(result.Diagnostics.Last().Message, Does.StartWith(path + ":"));
    }
}
