using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class QualityDecisionTests
{
    internal static string Contract(string policy = "severity-based") => QualityScopeTests.FileContract.Replace(
        "        mustBeGreaterThan: 0\n        customProperties:\n",
        $"        mustBeGreaterThan: 0\n        severity: warning\n        customProperties:\n          - vendor: packata\n            property: decisionPolicy\n            value: {policy}\n",
        StringComparison.Ordinal);

    [TestCase("strict", 1)]
    [TestCase("severity-based", 0)]
    [TestCase("advisory", 0)]
    [TestCase("observational", 0)]
    public async Task ContractPolicyAndExplicitOverrideGateTheSameScopedEvaluation(string policy, int exitCode)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Contract(policy));
        QualityScopeTests.WriteCsv(workspace);
        string[] command = ["quality", "run", source, "--id", "batch-has-rows", "--scope", "batch", "--scope-param", "batchId=absent"];
        var result = await CliWorkspace.Run(command);
        Assert.That(result.ExitCode, Is.EqualTo(exitCode), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That((string?)report["results"]![0]!["status"], Is.EqualTo("fail"));
        Assert.That((string?)report["results"]![0]!["severity"], Is.EqualTo("warning"));

        var overridden = await CliWorkspace.Run([..command, "--decision-policy", exitCode == 0 ? "strict" : "advisory"]);
        Assert.That(overridden.ExitCode, Is.EqualTo(exitCode == 0 ? 1 : 0), overridden.Error + overridden.Output);
        Assert.That((string?)JObject.Parse(overridden.Output)["results"]![0]!["status"], Is.EqualTo("fail"));
    }

    [TestCase("unknown")]
    [TestCase("123")]
    [TestCase("[strict]")]
    public async Task InvalidContractPolicyFailsValidation(string policy)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Contract(policy));
        var result = await CliWorkspace.Run("quality", "run", source);
        Assert.That(result.ExitCode, Is.EqualTo(2));
        Assert.That(result.Error, Does.Contain("ODCS_QUALITY_POLICY"));
        Assert.That(result.Output, Is.Empty);
    }

    [Test]
    public async Task DuplicatePolicyAndInvalidOverrideFailBeforeReading()
    {
        using var workspace = new CliWorkspace();
        var content = Contract().Replace("            value: severity-based",
            "            value: severity-based\n          - vendor: packata\n            property: decisionPolicy\n            value: strict",
            StringComparison.Ordinal);
        var source = workspace.Write("contract.yaml", content);
        var duplicate = await CliWorkspace.Run("quality", "run", source);
        Assert.That(duplicate.ExitCode, Is.EqualTo(2));
        Assert.That(duplicate.Error, Does.Contain("ODCS_QUALITY_POLICY"));
        Assert.That(duplicate.Output, Is.Empty);
        var invalid = await CliWorkspace.Run("quality", "run", source, "--decision-policy", "unknown");
        Assert.That(invalid.ExitCode, Is.EqualTo(2));
        Assert.That(invalid.Error, Does.Contain("--decision-policy must be"));
        Assert.That(invalid.Output, Is.Empty);
    }

    [Test]
    public async Task NonBlockingPolicyPreservesAnExecutionErrorAndItsReport()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Contract("advisory"));
        // The CSV has deliberately not been created.
        var result = await CliWorkspace.Run("quality", "run", source, "--id", "batch-has-rows");
        Assert.That(result.ExitCode, Is.EqualTo(2), result.Error + result.Output);
        Assert.That((string?)JObject.Parse(result.Output)["results"]![0]!["status"], Is.EqualTo("error"));
    }
}
