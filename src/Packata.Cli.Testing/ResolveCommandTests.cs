using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class ResolveCommandTests
{
    private const string Contract = """
        apiVersion: v3.2.0
        kind: DataContract
        id: source
        version: 1.0.0
        status: draft
        schema:
          - name: orders
            properties:
              - name: total
                authoritativeDefinitions:
                  - type: semanticDefinition
                    url: definitions/amount.yaml@1.2.0
        """;

    [Test]
    public async Task WritesOnlyContractToStdoutAndLeavesSourceUntouchedAsync()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("definitions/amount.yaml", "version: 1.2.0\nlogicalType: number\ndescription: Total in local currency");
        var source = workspace.Write("source.odcs.yaml", Contract);
        var result = await RunAsync(workspace, source, "--strict", "--schema-revision", "v3.2.0-20260908");
        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(result.Error, Is.Empty);
        var parsed = Packata.Application.ContractDocument.Parse(result.Output).Map().RequireValue();
        Assert.That(parsed.Assets[0].Schema!.Fields[0].Description, Is.EqualTo("Total in local currency"));
        Assert.That(result.Output, Does.Contain("definitions/amount.yaml@1.2.0"));
        Assert.That(File.ReadAllText(source), Is.EqualTo(Contract));
    }

    [Test]
    public async Task WritesNewFileAndRemovesOnlySuccessfulLinksAsync()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("definitions/amount.yaml", "version: 1.2.0\nlogicalType: number");
        var source = workspace.Write("source.odcs.yaml", Contract);
        var output = Path.Combine(workspace.Path, "published", "resolved.json");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var result = await RunAsync(workspace, source, "--output", output, "--strict", "--without-provenance");
        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(result.Output, Is.Empty);
        var field = JObject.Parse(File.ReadAllText(output))["schema"]![0]!["properties"]![0]!;
        Assert.That((string?)field["logicalType"], Is.EqualTo("number"));
        Assert.That(field["authoritativeDefinitions"]!.Count(), Is.Zero);
        var repeat = await RunAsync(workspace, source, "--output", output);
        Assert.That(repeat.ExitCode, Is.Not.Zero);
        Assert.That(JObject.Parse(File.ReadAllText(output))["schema"]![0]!["properties"]![0]!["authoritativeDefinitions"]!.Count(), Is.Zero);
    }

    [Test]
    public async Task StrictFailureProducesNoOutputAndNonStrictModeWarnsAsync()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("source.odcs.yaml", Contract);
        var output = Path.Combine(workspace.Path, "resolved.yaml");
        var strict = await RunAsync(workspace, source, "--strict", "--output", output);
        Assert.That(strict.ExitCode, Is.EqualTo(1));
        Assert.That(strict.Output, Is.Empty);
        Assert.That(strict.Error, Does.Contain("RES_READ").And.Contain("Error"));
        Assert.That(File.Exists(output), Is.False);
        var warning = await RunAsync(workspace, source, "--without-provenance");
        Assert.That(warning.ExitCode, Is.Zero);
        Assert.That(warning.Output, Does.Contain("definitions/amount.yaml@1.2.0"));
        Assert.That(warning.Error, Does.Contain("RES_READ").And.Contain("Warning"));
    }

    [Test]
    public async Task InvalidMaterializedContractsAndUnavailableRevisionsAreNeverWrittenAsync()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("definitions/amount.yaml", "version: 1.2.0\nlogicalType: number");
        var source = workspace.Write("source.odcs.yaml", Contract.Replace("status: draft", "unrecognized: true"));
        var output = Path.Combine(workspace.Path, "resolved.yaml");
        var invalid = await RunAsync(workspace, source, "--output", output);
        Assert.That(invalid.ExitCode, Is.EqualTo(1));
        Assert.That(File.Exists(output), Is.False);

        source = workspace.Write("source.odcs.yaml", Contract);
        var revision = await RunAsync(workspace, source, "--schema-revision", "v3.2.0-20260101", "--output", output);
        Assert.That(revision.ExitCode, Is.EqualTo(1));
        Assert.That(revision.Error, Does.Contain("VAL_SCHEMA_REVISION"));
        Assert.That(File.Exists(output), Is.False);
    }

    private static Task<CliResult> RunAsync(CliWorkspace workspace, string source, params string[] arguments)
        => CliWorkspace.RunWithEnvironment(new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path },
            ["contract", "resolve", source, .. arguments]);
}
