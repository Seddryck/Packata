using System.Text.Json;
using NUnit.Framework;

namespace Packata.LinkML.Testing;

public class ValidationTests
{
    [TestCase("""{"name":"example","id":"https://example.org/model","prefixes":{"ex":"https://example.org/"},"classes":{"Item":{"attributes":{"code":{"range":"string"}}}}}""", true)]
    [TestCase("""{"name":"example"}""", false)]
    public void ValidatesPinnedMetamodel(string json, bool valid)
    {
        using var document = JsonDocument.Parse(json);
        var result = LinkMLValidator.Validate(new SchemaDefinition(document.RootElement));
        Assert.That(result.IsValid, Is.EqualTo(valid), string.Join(Environment.NewLine, result.Diagnostics));
        Assert.That(result.HasUnevaluatedChecks, Is.True);
    }
    [Test]
    public void PermissiveModeRetainsUnknownPropertiesWithoutClaimingTheyWereValidated()
    {
        using var document = JsonDocument.Parse("""{"name":"example","id":"https://example.org/model","unrecognized":{"nested":false}}""");
        var schema = new SchemaDefinition(document.RootElement);
        Assert.That(LinkMLValidator.Validate(schema).IsValid, Is.False);
        var permissive = LinkMLValidator.Validate(schema, LinkMLValidationMode.Permissive);
        Assert.That(permissive.IsValid, Is.True);
        Assert.That(permissive.Diagnostics.Any(d => d.Code == "LINKML_UNEVALUATED" && d.Severity == Packata.Core.Contracts.MappingSeverity.Warning), Is.True);
    }
}
