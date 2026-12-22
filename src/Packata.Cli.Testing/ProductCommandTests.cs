using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class ProductCommandTests
{
    [Test]
    public async Task ValidatesInspectsAndResolvesFromProductDirectory()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("products/weather.odps.yaml", """
            kind: DataProduct
            apiVersion: v1.1.0
            id: weather
            outputPorts:
            - name: customers
              contractId: customer-contract
              version: 1.0.0
            """);
        workspace.Write("contracts/customers.odcs.yaml", CliWorkspace.Odcs);
        var validation = await CliWorkspace.Run("product", "validate", source, "--output-format", "json");
        Assert.That(validation.ExitCode, Is.Zero, validation.Error);
        Assert.That((bool?)JObject.Parse(validation.Output)["valid"], Is.True);
        var inspection = await CliWorkspace.Run("product", "inspect", source, "--output-format", "json");
        Assert.That(inspection.ExitCode, Is.Zero, inspection.Error);
        Assert.That((string?)JObject.Parse(inspection.Output)["product"]!["ports"]![0]!["direction"], Is.EqualTo("Output"));
        var resolved = await CliWorkspace.Run("product", "resolve", source, "--contract", "customer-contract@1.0.0=../contracts/customers.odcs.yaml", "--direction", "output", "--port", "customers", "--port-version", "1.0.0", "--output-format", "json");
        Assert.That(resolved.ExitCode, Is.Zero, resolved.Error + resolved.Output);
        Assert.That((bool?)JObject.Parse(resolved.Output)["complete"], Is.True);
        var unresolved = await CliWorkspace.Run("product", "resolve", source, "--output-format", "json");
        Assert.That(unresolved.ExitCode, Is.EqualTo(1));
        Assert.That((string?)JObject.Parse(unresolved.Output)["diagnostics"]![0]!["code"], Is.EqualTo("ODPS_CONTRACT_MISSING"));
    }

    [Test]
    public async Task ReportsInvalidVersionAsJson()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("invalid.odps.yaml", "kind: DataProduct\napiVersion: v1.0.0\nid: test");
        var result = await CliWorkspace.Run("product", "validate", source, "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That((string?)JObject.Parse(result.Output)["diagnostics"]![0]!["code"], Is.EqualTo("ODPS_VERSION"));
    }
}
