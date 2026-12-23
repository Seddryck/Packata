using System.Text.Json;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.LinkML;

namespace Packata.Application.Testing;

public class LinkMLSemanticTests
{
    [Test]
    public void RetainsDeclaredConceptAndMappingIdentity()
    {
        using var document = JsonDocument.Parse("""
            {"id":"https://example.org/model","name":"example","version":"1",
             "prefixes":{"ex":"https://example.org/"},"classes":{"Reading":
             {"class_uri":"ex:Measurement","attributes":{"value":{"range":"integer","slot_uri":"ex:value",
             "close_mappings":["missing:value"],"exact_mappings":["ex:amount"]}}}}}
            """);
        var result = LinkMLInference.Infer(new SchemaDefinition(document.RootElement));
        Assert.That(result.IsSuccessful, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        var asset = result.Contract.Assets.Single();
        Assert.That(asset.Semantics!.Concept!.ExpandedUri, Is.EqualTo("https://example.org/Measurement"));
        var metadata = asset.Schema!.Fields.Single().Semantics!;
        Assert.That(metadata.Mappings.Single(m => m.Relation == SemanticMappingRelation.Close).Target.ExpandedUri, Is.Null);
        Assert.That(metadata.Mappings.Single(m => m.Relation == SemanticMappingRelation.Exact).Target.ExpandedUri, Is.EqualTo("https://example.org/amount"));
        var diagnostics = new List<MappingDiagnostic>();
        var copy = SemanticMetadata.Read(metadata.Encode(), "$", diagnostics);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(copy!.Encode(), Is.EqualTo(metadata.Encode()));
    }
}
