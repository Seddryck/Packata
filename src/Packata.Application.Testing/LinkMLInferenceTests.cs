using System.Text.Json;
using NUnit.Framework;
using Packata.LinkML;

namespace Packata.Application.Testing;
public class LinkMLInferenceTests
{
    [Test]
    public void ImportsSelectedClassAndScalarConstraint()
    {
        using var document = JsonDocument.Parse("""
            {"id":"https://example.org/model","name":"example","classes":
              {"Reading":{"attributes":{"amount":{"range":"integer","required":true,"minimum_value":0}}}}}
            """);
        var result = LinkMLInference.Infer(new SchemaDefinition(document.RootElement), className: "Reading", assetId: "readings");
        Assert.That(result.IsSuccessful, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
        var field = result.Contract.Assets.Single().Schema!.Fields.Single();
        Assert.That(field.LogicalType, Is.EqualTo("integer"));
        Assert.That(field.Required, Is.True);
        Assert.That(field.Constraints.Single().Kind, Is.EqualTo("minimum"));
    }
}
