using System.Text.Json;
using NUnit.Framework;
using Packata.Core.Contracts;

namespace Packata.Core.Testing.Contracts;

public sealed class JsonSchemaInferenceTests
{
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
