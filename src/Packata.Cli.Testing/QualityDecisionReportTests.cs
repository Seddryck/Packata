using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Execution;
using YamlDotNet.RepresentationModel;

namespace Packata.Cli.Testing;

public sealed class QualityDecisionReportTests
{
    [TestCase("severity-based", "absent", "warn", "fail", 0)]
    [TestCase("strict", "absent", "reject", "fail", 1)]
    [TestCase("observational", "absent", "info", "fail", 0)]
    [TestCase("strict", "b", "accept", "pass", 0)]
    public async Task DecisionsAndMeasurementsRemainSeparate(string policy, string batch, string decision, string status, int exitCode)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", QualityDecisionTests.Contract());
        QualityScopeTests.WriteCsv(workspace);
        string[] command = ["quality", "run", source, "--id", "batch-has-rows", "--scope", "batch",
            "--scope-param", $"batchId={batch}", "--decision-policy", policy];
        var result = await CliWorkspace.Run(command);
        Assert.That(result.ExitCode, Is.EqualTo(exitCode), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        var envelope = QualityScopeTests.Property(report, "decision");
        var check = report["results"]!.Single();
        OorsReport.Validate(report);
        Assert.Multiple(() =>
        {
            Assert.That((string?)envelope["policy"], Is.EqualTo(policy));
            Assert.That((string?)envelope["outcome"], Is.EqualTo(decision));
            Assert.That((string?)envelope["scope"]!["parameters"]!["batchId"], Is.EqualTo(batch));
            Assert.That((string?)check["status"], Is.EqualTo(status));
            Assert.That((string?)check["severity"], Is.EqualTo("warning"));
            Assert.That((string?)QualityScopeTests.Property(report, "summary")["outcome"], Is.EqualTo(status));
            Assert.That((int?)check["measure"]!["value"], Is.EqualTo(status == "pass" ? 1 : 0));
        });
        if (status == "pass") Assert.That(envelope["reasons"], Is.Empty);
        else Assert.That((string?)envelope["reasons"]!.Single()["resultId"], Is.EqualTo((string?)check["id"]));

        if (policy != "severity-based") return;
        Assert.That((string?)envelope["reasons"]!.Single()["code"], Is.EqualTo("warning-severity-violation"));
        var exported = await CliWorkspace.Run([..command, "--output-format", "yaml"]);
        Assert.That(exported.ExitCode, Is.Zero, exported.Error);
        var yaml = new YamlStream();
        yaml.Load(new StringReader(exported.Output));
        var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
        var properties = (YamlSequenceNode)root["customProperties"];
        var yamlDecision = (YamlMappingNode)properties.Children.Cast<YamlMappingNode>()
            .Single(property => ((YamlScalarNode)property["property"]).Value == "decision")["value"];
        Assert.That(((YamlScalarNode)yamlDecision["outcome"]).Value, Is.EqualTo(decision));
    }

    [Test]
    public async Task MixedPoliciesUsePerResultDecisionsAndOorsResultIds()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", QualityDecisionTests.Contract().Replace(
            "- id: all-orders\n        type: library\n        metric: rowCount\n        mustBe: 3",
            "- id: batch-has-rows\n        type: library\n        metric: rowCount\n        mustBe: 4\n        customProperties:\n          - vendor: packata\n            property: decisionPolicy\n            value: observational",
            StringComparison.Ordinal).Replace("mustBeGreaterThan: 0", "mustBeGreaterThan: 3", StringComparison.Ordinal));
        QualityScopeTests.WriteCsv(workspace);
        var result = await CliWorkspace.Run("quality", "run", source);
        Assert.That(result.ExitCode, Is.Zero, result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        var envelope = QualityScopeTests.Property(report, "decision");
        var checks = report["results"]!.ToArray();
        var ids = checks.Select(check => (string?)check["id"]).ToArray();
        OorsReport.Validate(report);
        Assert.Multiple(() =>
        {
            Assert.That(envelope["policy"], Is.Null);
            Assert.That((string?)envelope["outcome"], Is.EqualTo("warn"));
            Assert.That(ids, Is.Unique);
            Assert.That(ids, Has.None.EqualTo("batch-has-rows"));
            Assert.That(envelope["reasons"]!.Select(reason => (string?)reason["resultId"]), Is.EqualTo(ids));
            Assert.That(checks.Select(check => (string?)check["status"]), Is.All.EqualTo("fail"));
            Assert.That(checks.Select(check => (string?)QualityScopeTests.Property(check, "decision")["outcome"]),
                Is.EqualTo(new[] { "warn", "info" }));
        });
    }

    [Test]
    public async Task DecisionsAreAbsentWithoutPolicyAndDoNotMaskReportDeliveryErrors()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", QualityScopeTests.FileContract);
        QualityScopeTests.WriteCsv(workspace);
        var result = await CliWorkspace.Run("quality", "run", source);
        Assert.That(result.ExitCode, Is.Zero, result.Error);
        var report = JObject.Parse(result.Output);
        Assert.That(report.SelectTokens("$..customProperties[*].property").Values<string>(), Has.None.EqualTo("decision"));
        var failed = await CliWorkspace.Run("quality", "run", source, "--decision-policy", "advisory",
            "--output", Path.Combine(source, "report.json"));
        Assert.That(failed.ExitCode, Is.EqualTo(2));
    }

    [Test]
    public void CustomDecisionDetailsUseReportRedactionAndCarryWorkIdentity()
    {
        var now = DateTimeOffset.UtcNow;
        var contract = new DataContract(new("contract", Version: "1"), new(), [], [], new());
        var source = new ContractSource("contract.yaml", new Uri("file:///"), new object()) { OriginalText = "id: contract" };
        var evaluation = new QualityRunReport("run", now, now, TimeSpan.Zero, [], [])
        {
            WorkId = "batch-001",
            Decision = new("custom", DecisionOutcome.Info, [new("token=private-test-value")])
        };
        var report = OorsReport.Create(evaluation, contract, "v3.2.0", source, new());
        var decision = QualityScopeTests.Property(report, "decision");
        Assert.That((string?)decision["workId"], Is.EqualTo("batch-001"));
        Assert.That(decision.ToString(), Does.Not.Contain("private-test-value"));
    }
}
