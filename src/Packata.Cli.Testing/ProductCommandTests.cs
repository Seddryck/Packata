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

    [Test]
    public async Task MissingProductSourceValidationMatchesContractValidation()
    {
        using var workspace = new CliWorkspace();
        var missing = Path.Combine(workspace.Path, "unavailable.yaml");
        var contract = await CliWorkspace.Run("contract", "validate", missing, "--output-format", "json");
        var product = await CliWorkspace.Run("product", "validate", missing, "--output-format", "json");
        Assert.That(contract.ExitCode, Is.EqualTo(3), contract.Error);
        Assert.That(product.ExitCode, Is.EqualTo(contract.ExitCode), product.Error);
        Assert.That(product.Error, Is.EqualTo(contract.Error));
        var report = JObject.Parse(product.Output);
        Assert.That(JToken.DeepEquals(report, JObject.Parse(contract.Output)), Is.True);
        Assert.That((string?)report["diagnostics"]![0]!["code"], Is.EqualTo("CLI003"));
        Assert.That(report["layers"]!.Select(layer => (string?)layer["state"]), Is.All.EqualTo("Skipped"));
    }

    [Test]
    public async Task MissingProductSourceInspectionMatchesContractInspection()
    {
        using var workspace = new CliWorkspace();
        var missing = Path.Combine(workspace.Path, "unavailable.yaml");
        var contract = await CliWorkspace.Run("contract", "inspect", missing, "--output-format", "json");
        var product = await CliWorkspace.Run("product", "inspect", missing, "--output-format", "json");
        Assert.That(product.ExitCode, Is.EqualTo(3));
        Assert.That(product.ExitCode, Is.EqualTo(contract.ExitCode));
        Assert.That(product.Output, Is.Empty);
        Assert.That(product.Error, Does.Contain("CLI003"));
        Assert.That(product.Error, Is.EqualTo(contract.Error));
    }

    [Test]
    public async Task MissingProductSourceResolutionMatchesContractResolution()
    {
        using var workspace = new CliWorkspace();
        var missing = Path.Combine(workspace.Path, "unavailable.yaml");
        var contract = await CliWorkspace.Run("contract", "resolve", missing);
        var product = await CliWorkspace.Run("product", "resolve", missing, "--output-format", "json");
        Assert.That(product.ExitCode, Is.EqualTo(contract.ExitCode));
        Assert.That(contract.Error, Does.Contain("RES_READ"));
        Assert.That((string?)JObject.Parse(product.Output)["diagnostics"]![0]!["code"], Is.EqualTo("RES_READ"));
    }
    [TestCase("validate")]
    [TestCase("inspect")]
    [TestCase("resolve")]
    public async Task ReportsOutputIoFailureWithoutOverwritingExistingFile(string action)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("product.odps.yaml", "kind: DataProduct\napiVersion: v1.1.0\nid: p\noutputPorts: [{name: output}]");
        var existing = workspace.Write("report.json", "original");
        var result = await CliWorkspace.Run("product", action, source, "--output-format", "json", "--output", existing);
        Assert.That(result.ExitCode, Is.EqualTo(3), result.Error);
        Assert.That(result.Error, Does.Contain("CLI003"));
        Assert.That(File.ReadAllText(existing), Is.EqualTo("original"));
    }
}
