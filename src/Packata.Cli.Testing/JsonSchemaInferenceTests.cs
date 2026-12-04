using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class JsonSchemaInferenceTests
{
    private const string Schema = """
        {
          "$schema":"https://json-schema.org/draft/2020-12/schema",
          "type":"object",
          "required":["id"],
          "properties":{
            "id":{"type":["integer","null"],"minimum":1,"exclusiveMaximum":5},
            "note":{"type":"string","maxLength":12,"pattern":"^[a-z]+$","enum":["null","yes"]},
            "rows":{"type":"array","minItems":1,"items":{"type":"object","required":["active"],
              "properties":{"active":{"type":"boolean"},"seen":{"type":"string","format":"date-time"}}}}
          }
        }
        """;

    [Test]
    public async Task Infer_ReportsFieldsWithoutWritingByDefault()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("orders.json", Schema);
        var result = await workspace.RunInWorkspace("schema", "infer", source, "--input-format", "json-schema");
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        Assert.That(result.Output, Does.Contain("dataset").And.Contain("Nullable").And.Contain("Required").And.Contain("rows[]."));
        Assert.That(Directory.GetFiles(workspace.Path), Is.EqualTo(new[] { source }));
    }

    [Test]
    public async Task Infer_WritesValidOdcsAndExportsItsRepresentableSchema()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("orders.json", Schema);
        var target = Path.Combine(workspace.Path, "contract.yaml");
        var result = await CliWorkspace.Run("schema", "infer", source, "--input-format", "json-schema",
            "--asset", "orders", "--output", target, "--output-format", "odcs");
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        Assert.That(result.Output, Does.Contain("JSI003").And.Contain("nullability"));

        var validation = await CliWorkspace.Run("contract", "validate", target);
        Assert.That(validation.ExitCode, Is.Zero, validation.Output + validation.Error);
        var output = Path.Combine(workspace.Path, "exported.json");
        var export = await CliWorkspace.Run("schema", "export", target, "--asset", "orders", "--output-format", "json-schema", "--output", output);
        Assert.That(export.ExitCode, Is.Zero, export.Output + export.Error);

        var actual = JObject.Parse(File.ReadAllText(output));
        var expected = JObject.Parse(Schema);
        expected["properties"]!["id"]!["type"] = "integer";
        Assert.Multiple(() =>
        {
            Assert.That(JToken.DeepEquals(actual["properties"], expected["properties"]), Is.True, actual.ToString());
            Assert.That(JToken.DeepEquals(actual["required"], expected["required"]), Is.True);
            Assert.That((bool?)actual["additionalProperties"], Is.True);
            Assert.That(File.ReadAllText(source), Is.EqualTo(Schema));
        });
    }

    [Test]
    public async Task UnitAnnotationRoundTripsThroughNativeOdcs()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("config.json", """{"mapping.odcs.enableUcumUnits":"true"}""");
        var environment = new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path };
        var source = workspace.Write("energy.json", """
            {"type":"object","properties":{"a":{"type":"number","x-packata-unit":"MW"},"b":{"type":"number","x-packata-unit":"mW"}}}
            """);
        var target = Path.Combine(workspace.Path, "energy.odcs.yaml");
        var output = Path.Combine(workspace.Path, "roundtrip.json");
        var inference = await CliWorkspace.RunWithEnvironment(environment, "schema", "infer", source,
            "--input-format", "json-schema", "--output-format", "odcs", "--output", target);
        Assert.That(inference.ExitCode, Is.Zero, inference.Output + inference.Error);
        var validation = await CliWorkspace.RunWithEnvironment(environment, "contract", "validate", target, "--schema");
        Assert.That(validation.ExitCode, Is.Zero, validation.Output + validation.Error);
        var export = await CliWorkspace.RunWithEnvironment(environment, "schema", "export", target, "--asset", "dataset",
            "--output-format", "json-schema", "--output", output);
        Assert.That(export.ExitCode, Is.Zero, export.Output + export.Error);
        var fields = JObject.Parse(File.ReadAllText(output))["properties"]!;
        Assert.That((string?)fields["a"]!["x-packata-unit"], Is.EqualTo("MW"));
        Assert.That((string?)fields["b"]!["x-packata-unit"], Is.EqualTo("mW"));
    }

    [Test]
    public async Task Infer_WritesValidDataPackageAndReportsProjectionLoss()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("orders.json", Schema);
        var target = Path.Combine(workspace.Path, "datapackage.json");
        var result = await CliWorkspace.Run("infer", source, "--input-format", "json-schema", "--output", target, "--output-format", "datapackage");
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        var diagnostics = string.Join(" ", result.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Assert.That(diagnostics, Does.Contain("JSI003").And.Contain("individual presence").And.Contain("Nested structure"));

        var validation = await CliWorkspace.Run("contract", "validate", target);
        Assert.That(validation.ExitCode, Is.Zero, validation.Output + validation.Error);
        var output = JObject.Parse(File.ReadAllText(target));
        Assert.That((int?)output.SelectToken("resources[0].schema.fields[0].constraints.minimum"), Is.EqualTo(1));
        Assert.That((bool?)output.SelectToken("resources[0].schema.fields[1].constraints.required"), Is.True);
        Assert.That((string?)output.SelectToken("resources[0].schema.fields[1].constraints.enum[0]"), Is.EqualTo("null"));
        Assert.That((int?)output.SelectToken("resources[0].schema.fields[2].constraints.jsonSchema.minItems"), Is.EqualTo(1));
        Assert.That((string?)output.SelectToken("resources[0].schema.fields[2].constraints.jsonSchema.items.properties.active.type"), Is.EqualTo("boolean"));
    }

    [Test]
    public async Task Infer_UnsupportedKeywordDoesNotCreateOutput()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("schema.json", """{"type":"object","properties":{"x":{"allOf":[{"type":"string"}]}}}""");
        var target = Path.Combine(workspace.Path, "contract.yaml");
        var result = await CliWorkspace.Run("schema", "infer", source, "--input-format", "json-schema",
            "--output", target, "--output-format", "odcs");
        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That(result.Output, Does.Contain("$/properties/x/allOf"));
        Assert.That(File.Exists(target), Is.False);
    }

    [TestCase("--write", null)]
    [TestCase("--output", "contract.yaml")]
    [TestCase("--output-format", "odcs")]
    public async Task Infer_RejectsAmbiguousOutputOptions(string option, string? value)
    {
        string[] arguments = ["schema", "infer", "missing.json", "--input-format", "json-schema", option];
        var result = await CliWorkspace.Run(value is null ? arguments : [.. arguments, value]);
        Assert.That(result.ExitCode, Is.EqualTo(2));
    }

    [Test]
    public async Task Infer_DoesNotReplaceAnExistingOutput()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("orders.json", Schema);
        var target = workspace.Write("contract.yaml", "existing");
        var result = await CliWorkspace.Run("schema", "infer", source, "--input-format", "json-schema",
            "--output", target, "--output-format", "odcs");
        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That(File.ReadAllText(target), Is.EqualTo("existing"));
    }
}
