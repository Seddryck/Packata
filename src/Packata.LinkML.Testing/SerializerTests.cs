using NUnit.Framework;

namespace Packata.LinkML.Testing;

public class SerializerTests
{
    [Test]
    public void CrossFormatPreservesDeclarations()
    {
        const string yaml = """
            id: https://example.org/model
            name: example
            imports: [linkml:types]
            classes:
              Item:
                attributes:
                  code:
                    range: string
                    required: false
                    extra: { count: 0, values: [null, true, "false"] }
            """;
        using var source = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml));
        var schema = LinkMLSerializer.Deserialize(source, LinkMLSerializationFormat.Yaml);
        using var output = new MemoryStream();
        LinkMLSerializer.Serialize(schema, output, LinkMLSerializationFormat.Json);
        output.Position = 0;
        var copy = LinkMLSerializer.Deserialize(output, LinkMLSerializationFormat.Json);
        Assert.That(copy.Classes["Item"].Attributes["code"].Required, Is.False);
        Assert.That(copy.Document.GetRawText(), Does.Contain("extra"));
        Assert.That(copy.Imports, Is.EqualTo(new[] { "linkml:types" }));
    }
}
