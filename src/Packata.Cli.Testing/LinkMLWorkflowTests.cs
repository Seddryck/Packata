using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class LinkMLWorkflowTests
{
    [TestCase("odcs", "readings.odcs.yaml")]
    [TestCase("datapackage", "datapackage.json")]
    public async Task SelectedClassDraftValidatesAgainstReferenceModel(string format, string outputName)
    {
        using var workspace = new CliWorkspace();
        const string model = """
            id: https://example.org/model
            name: example
            prefixes:
              ex: https://example.org/
            classes:
              Reading:
                class_uri: ex:Reading
                attributes:
                  power:
                    range: integer
                    required: true
                    slot_uri: ex:power
            """;
        var source = workspace.Write("model.yaml", model);
        var target = Path.Combine(workspace.Path, outputName);
        var infer = await workspace.RunInWorkspace("schema", "infer", source, "--input-format", "linkml",
            "--class", "Reading", "--asset", "readings", "--output-format", format, "-o", target);
        Assert.That(infer.ExitCode, Is.Zero, infer.Output + infer.Error);
        var validation = await workspace.RunInWorkspace("contract", "validate", target,
            "--model", source, "--model-format", "linkml", "--output-format", "json");
        Assert.That(validation.ExitCode, Is.Zero, validation.Output + validation.Error);
        Assert.That((string?)JObject.Parse(validation.Output)["status"], Is.EqualTo("Conformant"));
        var exported = Path.Combine(workspace.Path, "export.linkml.json");
        var export = await workspace.RunInWorkspace("schema", "export", target, "--asset", "readings", "--output-format", "linkml",
            "--profile", "json", "-o", exported);
        Assert.That(export.ExitCode, Is.Zero, export.Output + export.Error);
        Assert.That((string?)JObject.Parse(File.ReadAllText(exported)).SelectToken("classes.*.attributes.power.slot_uri"), Is.EqualTo("https://example.org/power"));
        Assert.That(File.ReadAllText(source), Is.EqualTo(model));
    }
}
