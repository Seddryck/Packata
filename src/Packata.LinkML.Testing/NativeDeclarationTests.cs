using System.Text.Json;
using NUnit.Framework;

namespace Packata.LinkML.Testing;

public class NativeDeclarationTests
{
    [Test]
    public void BundledTypesSchemaRoundTrips()
    {
        using var source = typeof(SchemaDefinition).Assembly.GetManifestResourceStream("Packata.LinkML.Schema.types.yaml")!;
        var schema = LinkMLSerializer.Deserialize(source, LinkMLSerializationFormat.Yaml);
        Assert.That(schema.Types["integer"].Base, Is.EqualTo("int"));
        using var output = new MemoryStream();
        LinkMLSerializer.Serialize(schema, output, LinkMLSerializationFormat.Json);
        output.Position = 0;
        var copy = LinkMLSerializer.Deserialize(output, LinkMLSerializationFormat.Json);
        Assert.That(System.Text.Json.Nodes.JsonNode.DeepEquals(System.Text.Json.Nodes.JsonNode.Parse(schema.Document.GetRawText()), System.Text.Json.Nodes.JsonNode.Parse(copy.Document.GetRawText())), Is.True);
    }

    [Test]
    public void DuplicateJsonPropertyIsRejected()
    {
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("""{"name":"one","name":"two"}"""));
        Assert.Throws<LinkMLDocumentException>(() => LinkMLSerializer.Deserialize(input, LinkMLSerializationFormat.Json));
    }
}
