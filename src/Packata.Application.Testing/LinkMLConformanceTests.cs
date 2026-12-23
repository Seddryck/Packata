using System.Text.Json;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.LinkML;

namespace Packata.Application.Testing;

public class LinkMLConformanceTests
{
    [TestCase("kW", true, ModelConformanceStatus.Conformant)]
    [TestCase("kW", false, ModelConformanceStatus.Nonconformant)]
    [TestCase("s", true, ModelConformanceStatus.Nonconformant)]
    public void ComparesExplicitBindingsAndUnits(string unit, bool convert, ModelConformanceStatus expected)
    {
        using var document = JsonDocument.Parse("""
            {"id":"https://example.org/model","name":"example","version":"1",
             "classes":{"Reading":{"attributes":{"power":{"range":"decimal","required":true,"unit":{"ucum_code":"MW"}}}}}}
            """);
        var field = new DataField("measured", "number", Required: true) { Unit = unit };
        var contract = new DataContract(new("contract"), new(), [new DataAsset("data", "data", null, null, AssetKind.Object, new([field]))], [], new());
        var bindings = new Dictionary<string, LinkMLClassBinding> { ["data"] = new("Reading", new Dictionary<string, string> { ["measured"] = "power" }) };
        var report = LinkMLConformance.Evaluate(contract, new SchemaDefinition(document.RootElement), bindings: bindings, policy: new(convert));
        Assert.That(report.Status, Is.EqualTo(expected), string.Join(Environment.NewLine, report.Findings.Concat<object>(report.Diagnostics)));
    }
}
