using NUnit.Framework;

namespace Packata.LinkML.Testing;

public class SerializerTests
{
    [Test]
    public void ExplicitFloatTagPreservesNumberKind()
    {
        using var input = new MemoryStream("name: example\nid: https://example.org/model\nextra: [!!float 2, 2.5, 2]"u8.ToArray());
        var schema = LinkMLSerializer.Deserialize(input, LinkMLSerializationFormat.Yaml);
        Assert.That(schema.Document.GetProperty("extra").GetRawText(), Is.EqualTo("[2.0,2.5,2]"));
    }

    [TestCase(".nan")]
    [TestCase("-.inf")]
    public void NonfiniteNumbersCannotBeConvertedToJson(string literal)
    {
        using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"name: example\nextra: {literal}"));
        var error = Assert.Throws<LinkMLDocumentException>(() => LinkMLSerializer.Deserialize(input, LinkMLSerializationFormat.Yaml));
        Assert.That(error!.Message, Does.Contain("NUM007"));
    }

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
