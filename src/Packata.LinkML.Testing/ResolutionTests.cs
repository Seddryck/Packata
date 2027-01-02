using System.Text.Json;
using NUnit.Framework;

namespace Packata.LinkML.Testing;

public class ResolutionTests
{
    [TestCase("1e400", "2")]
    [TestCase("2", "1e-400")]
    public void InheritedBoundsRequireExactOperands(string inherited, string local)
    {
        using var document = JsonDocument.Parse($$$"""
            {"id":"https://example.org/model","name":"example",
             "slots":{"base":{"range":"decimal","minimum_value":{{{inherited}}}},
                      "child":{"is_a":"base","minimum_value":{{{local}}}}},
             "classes":{"Reading":{"slots":["child"]}} }
            """);
        var view = LinkMLSchemaView.Resolve(new SchemaDefinition(document.RootElement));
        Assert.That(view.IsSuccessful, Is.False);
        Assert.That(view.Diagnostics.Any(d => d.Code == "NUM005"), Is.True);
    }

    [Test]
    public void DerivesInheritedSlotsAndOverridesUsage()
    {
        using var document = JsonDocument.Parse("""
            {"id":"https://example.org/model","name":"example","imports":["linkml:types"],
             "slots":{"code":{"range":"string","required":false}},
             "classes":{"Base":{"slots":["code"]},"Child":{"is_a":"Base","slot_usage":{"code":{"required":true}}}}}
            """);
        var schema = new SchemaDefinition(document.RootElement);
        var view = LinkMLSchemaView.Resolve(schema);
        Assert.That(view.IsSuccessful, Is.True, string.Join(Environment.NewLine, view.Diagnostics));
        Assert.That(view.Classes["Child"].Slots["code"].Definition.Required, Is.True);
        Assert.That(view.Classes["Base"].Slots["code"].Definition.Required, Is.False);
        Assert.That(schema.Slots["code"].Required, Is.False);
    }
    [Test]
    public void InheritedSlotBoundsAreIntersected()
    {
        using var document = JsonDocument.Parse("""
            {"id":"https://example.org/model","name":"example",
             "slots":{"base":{"range":"integer","minimum_value":5},"child":{"is_a":"base","minimum_value":0}},
             "classes":{"Reading":{"slots":["child"]}}}
            """);
        var view = LinkMLSchemaView.Resolve(new SchemaDefinition(document.RootElement));
        Assert.That(view.IsSuccessful, Is.True, string.Join(Environment.NewLine, view.Diagnostics));
        Assert.That(view.Classes["Reading"].Slots["child"].Definition.Property("minimum_value").GetInt32(), Is.EqualTo(5));
    }
    [Test]
    public void ResolvesTransitiveRelativeImportsAndLocalOverride()
    {
        var documents = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["base.yaml"] = """{"name":"base","id":"https://example.org/base","slots":{"code":{"range":"integer"}}}""",
            ["middle.yaml"] = """{"name":"middle","id":"https://example.org/middle","imports":["base"],"classes":{"Parent":{"slots":["code"]}}}""",
        };
        using var root = JsonDocument.Parse("""
            {"id":"https://example.org/root","name":"root","imports":["middle"],
             "slots":{"code":{"range":"string"}},"classes":{"Child":{"is_a":"Parent"}}}
            """);
        var view = LinkMLSchemaView.Resolve(new SchemaDefinition(root.RootElement), new Uri("file:///models/root.yaml"), new MemoryResolver(documents));
        Assert.That(view.IsSuccessful, Is.True, string.Join(Environment.NewLine, view.Diagnostics));
        Assert.That(view.Classes["Child"].Slots["code"].Definition.Range, Is.EqualTo("string"));
        Assert.That(view.Diagnostics.Any(d => d.Code == "LINKML_SHADOWED"), Is.True);
    }

    private sealed class MemoryResolver(IReadOnlyDictionary<string, string> documents) : ILinkMLImportResolver
    {
        public SchemaDefinition Load(Uri uri, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(documents[Path.GetFileName(uri.LocalPath)]);
            return new SchemaDefinition(document.RootElement);
        }
    }
}
