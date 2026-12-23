using System.Text.RegularExpressions;
using NUnit.Framework;
using Packata.Application;
using Packata.Application.Validation;
using Packata.Core.Contracts;

namespace Packata.Cli.Testing;

[TestFixture]
public sealed class DirectInferenceTests
{
    [TestCase("odcs", "contract.yaml")]
    [TestCase("datapackage", "datapackage.json")]
    public async Task Writes_valid_file_descriptor_with_a_reusable_binding(string format, string output)
    {
        using var workspace = new CliWorkspace();
        const string data = "id;name\n1;Alice\n2;Bob\n";
        workspace.Write("rows.csv", data);
        var target = Path.Combine(workspace.Path, output);
        var result = await workspace.RunInWorkspace("schema", "infer", "--file", "rows.csv", "--header", "present",
            "--asset", "customers", "--output", output, "--output-format", format);
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        Assert.That(DescriptorValidation.Validate(File.ReadAllText(target), format).Valid, Is.True);
        using var document = ContractDocument.Load(target);
        Assert.That(document.Contract.Assets.Single().Schema!.Fields.Select(field => field.Name),
            Is.EqualTo(new[] { "id", "name" }));
        var again = await workspace.RunInWorkspace("schema", "infer", output, "--asset", "customers");
        Assert.That(again.ExitCode, Is.Zero, again.Output + again.Error);
        Assert.That(File.ReadAllText(Path.Combine(workspace.Path, "rows.csv")), Is.EqualTo(data));
    }

    [TestCase("my-book.xlsx", "xlsx", "--sheet-number", "1")]
    [TestCase("iris.parquet", "parquet")]
    public async Task Direct_file_dispatches_to_the_existing_provider(string fixture, string format, params string[] options)
    {
        using var workspace = new CliWorkspace();
        File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", fixture), Path.Combine(workspace.Path, "input"));
        var result = await workspace.RunInWorkspace(["infer", "--file", "input", "--file-format", format, .. options]);
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        var plainOutput = Regex.Replace(result.Output, @"\x1b\[[0-9;]*m", "", RegexOptions.None, TimeSpan.FromSeconds(1));
        Assert.That(plainOutput, Does.Contain("File format: " + format));
        Assert.That(Directory.GetFiles(workspace.Path).Select(Path.GetFileName), Is.EqualTo(new[] { "input" }));

        foreach (var (standard, target) in new[] { ("odcs", "contract.yaml"), ("datapackage", "datapackage.json") })
        {
            var saved = await workspace.RunInWorkspace(["infer", "--file", "input", "--file-format", format,
                "--output", target, "--output-format", standard, .. options]);
            Assert.That(saved.ExitCode, Is.Zero, saved.Output + saved.Error);
            var reopened = await workspace.RunInWorkspace("schema", "infer", target, "--asset", "dataset");
            Assert.That(reopened.ExitCode, Is.Zero, reopened.Output + reopened.Error);
        }
    }

    [Test]
    public async Task Writes_schema_only_when_a_local_path_cannot_be_kept_in_a_data_package()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("rows.csv", "id,name\n1,Alice\n2,Bob\n");
        const string output = "nested/datapackage.json";
        var result = await workspace.RunInWorkspace("schema", "infer", "--file", "rows.csv", "--header", "present",
            "--output", output, "--output-format", "datapackage");
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        Assert.That(result.Output, Does.Contain("schema only"));
        var content = File.ReadAllText(Path.Combine(workspace.Path, output));
        Assert.That(DescriptorValidation.Validate(content, "datapackage").Valid, Is.True);
        Assert.That(content, Does.Not.Contain("rows.csv"));
    }

    [TestCase("schema", "infer", "contract.yaml", "--file", "rows.csv")]
    [TestCase("infer", "--file", "rows.csv", "--table", "customers", "--connection-env", "DB_URL")]
    [TestCase("schema", "infer", "--file", "rows.csv", "--input-format", "json-schema")]
    [TestCase("schema", "infer", "--file", "rows.csv", "--write")]
    [TestCase("schema", "infer", "--table", "customers", "--connection-env", "DB_URL", "--output", "contract.yaml")]
    [TestCase("schema", "infer", "--table", "customers", "--connection-env", "source=DB_URL")]
    [TestCase("schema", "infer", "--table", "customers", "--connection-env", "9DB_URL")]
    public async Task Rejects_conflicting_or_incomplete_direct_options(params string[] args)
    {
        using var workspace = new CliWorkspace();
        var result = await workspace.RunInWorkspace(args);
        Assert.That(result.ExitCode, Is.EqualTo(2), result.Output + result.Error);
        Assert.That(Directory.GetFiles(workspace.Path), Is.Empty);
    }

    [TestCase("?option=value")]
    [TestCase("#fragment")]
    public void Database_binding_omits_runtime_url_suffix(string suffix)
    {
        using var workspace = new CliWorkspace();
        const string url = "postgresql://localhost/warehouse";
        var asset = new DataAsset("dataset", "dataset", "customers", null, AssetKind.Table, null, []);
        var endpoint = new DataEndpoint("source", null, EndpointKind.Database, null,
            new ConnectionLocation("postgresql", ConnectionUrl: url + suffix));
        var warnings = new List<string>();

        var binding = DirectInferenceBinding.ForDatabase(asset, endpoint, Path.Combine(workspace.Path, "contract.yaml"), warnings);

        Assert.That(binding.Connection?.ConnectionUrl, Is.EqualTo(url));
        Assert.That(warnings, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Invalid_database_environment_value_is_redacted()
    {
        var result = await CliWorkspace.RunWithEnvironment(new Dictionary<string, string?> { ["PACKATA_DIRECT_URL"] = "invalid-secret-value" },
            "schema", "infer", "--table", "customers", "--connection-env", "PACKATA_DIRECT_URL");
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Output + result.Error, Does.Contain("valid database connection URL").And.Not.Contain("invalid-secret-value"));
    }

    [Test]
    public async Task Connector_failure_does_not_echo_the_runtime_url()
    {
        using var workspace = new CliWorkspace();
        var environment = new Dictionary<string, string?>
        {
            ["PACKATA_CONFIG_HOME"] = workspace.Path,
            ["PACKATA_DIRECT_URL"] = "unavailable-provider://test-user:test-password@localhost/db?token=test-token"
        };
        var result = await CliWorkspace.RunWithEnvironment(environment,
            "schema", "infer", "--table", "customers", "--connection-env", "PACKATA_DIRECT_URL");
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Output + result.Error, Does.Not.Contain("test-user").And.Not.Contain("test-password").And.Not.Contain("test-token"));
    }
}
