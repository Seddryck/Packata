using NUnit.Framework;
using Packata.Application.Generation;
using Packata.Core.Contracts;
using Packata.LinkML;

namespace Packata.Application.Testing;

public class LinkMLExportTests
{
    [TestCase(null)]
    [TestCase("json")]
    public void ExportsValidSchemaAndImportsIt(string? profile)
    {
        var asset = new DataAsset("reading", "Reading", null, null, AssetKind.Object,
            new DataSchema([new DataField("value", "integer", Required: true, Constraints: [new("minimum", 0)])]));
        var output = SchemaDocumentSerializer.Serialize(asset, "linkml", profile: profile);
        Assert.That(output.IsSuccessful, Is.True, string.Join(Environment.NewLine, output.Diagnostics));
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(output.Content!));
        var schema = LinkMLSerializer.Deserialize(stream, profile == "json" ? LinkMLSerializationFormat.Json : LinkMLSerializationFormat.Yaml);
        var imported = LinkMLInference.Infer(schema);
        Assert.That(imported.IsSuccessful, Is.True, string.Join(Environment.NewLine, imported.Diagnostics));
        Assert.That(imported.Contract.Assets.Single().Schema!.Fields.Single().LogicalType, Is.EqualTo("integer"));
    }
}
