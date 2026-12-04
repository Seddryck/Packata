using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public class InlineJsonCommandTests
{
    [Test]
    public async Task Inspect_loads_and_maps_large_inline_data_without_expanding_rows()
    {
        using var workspace = new CliWorkspace();
        // This would exceed the bounded descriptor metadata tree if the rows were included in it.
        var rows = string.Join(",", Enumerable.Repeat("""{"id":1,"name":"payload-value"}""", 21_000));
        var path = workspace.Write("datapackage.json", Descriptor(rows));

        var result = await CliWorkspace.Run("contract", "inspect", path, "--output-format", "json");

        Assert.That(result.ExitCode, Is.Zero, result.Error);
        var contract = JObject.Parse(result.Output)["contract"]!;
        Assert.That((string?)contract["endpoints"]![0]!["kind"], Is.EqualTo("Inline"));
        Assert.That((string?)contract["identity"]!["id"], Is.EqualTo("package-name"));
        Assert.That((string?)contract["assets"]![0]!["schema"]!["fields"]![0]!["name"], Is.EqualTo("id"));
        Assert.That(result.Output, Does.Not.Contain("payload-value"));
    }

    [TestCase("""{"id":"invalid"}""", true)]
    [TestCase("""{"id":}""", false)]
    public async Task Preview_distinguishes_invalid_rows_from_invalid_JSON(string last, bool validJson)
    {
        using var workspace = new CliWorkspace();
        var rows = string.Join(",", Enumerable.Repeat("""{"id":1}""", 10).Append(last));
        var path = workspace.Write("datapackage.json", Descriptor(rows));
        var preview = await CliWorkspace.Run("data", "preview", path, "--asset", "customers", "--limit", "10", "--output-format", "json");

        if (validJson)
        {
            Assert.That(preview.ExitCode, Is.Zero, preview.Error);
            Assert.That(JObject.Parse(preview.Output)["rows"]!.Count(), Is.EqualTo(10));
            var throughBadRow = await CliWorkspace.Run("data", "preview", path, "--asset", "customers", "--limit", "11", "--output-format", "json");
            Assert.That(throughBadRow.ExitCode, Is.Not.Zero);
            Assert.That(throughBadRow.Output, Is.Empty);
            Assert.That(throughBadRow.Error, Does.Contain("row 11"));
        }
        else
        {
            Assert.That(preview.ExitCode, Is.Not.Zero);
            Assert.That(preview.Output, Is.Empty);
            Assert.That(preview.Error, Does.Contain("CLI001"));
        }
    }

    [Test]
    public async Task Preview_reads_existing_YAML_inline_rows()
    {
        using var workspace = new CliWorkspace();
        var path = workspace.Write("datapackage.yaml", """
            name: sample
            resources:
              - name: customers
                data:
                  - {id: 1, name: Alice}
                  - {id: 2}
                schema:
                  fields:
                    - {name: id, type: integer}
                    - {name: name, type: string}
            """);
        var result = await CliWorkspace.Run("data", "preview", path, "--asset", "customers", "--output-format", "json");

        Assert.That(result.ExitCode, Is.Zero, result.Error);
        var rows = JObject.Parse(result.Output)["rows"]!;
        Assert.That((int?)rows[0]![0], Is.EqualTo(1));
        Assert.That((string?)rows[0]![1], Is.EqualTo("Alice"));
        Assert.That(rows[1]![1]!.Type, Is.EqualTo(JTokenType.Null));
    }

    private static string Descriptor(string rows) => $$$"""
        {"resources":[{"data":[{{{rows}}}],"name":"customers","schema":{"fields":[{"name":"id","type":"integer"}]}}],
         "name":"package-name"}
        """;
}
