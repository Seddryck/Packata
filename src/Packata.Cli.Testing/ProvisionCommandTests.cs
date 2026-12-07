using NUnit.Framework;

namespace Packata.Cli.Testing;

[TestFixture]
public sealed class ProvisionCommandTests
{
    internal const string Contract = """
        {"name":"sample","resources":[
          {"name":"customers","path":"missing.csv","format":"csv",
           "schema":{"fields":[{"name":"id","type":"integer"}]}}
        ]}
        """;

    [TestCase("--schema-only", true, false)]
    [TestCase("--data-only", false, true)]
    [TestCase(null, true, true)]
    public async Task Dry_run_needs_no_target_secret_source_data_or_connector(string? mode, bool schema, bool data)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("datapackage.json", Contract);
        var store = Path.Combine(workspace.Path, "uncreated-store");
        var environment = new Dictionary<string, string?>
        {
            ["PACKATA_CONFIG_HOME"] = workspace.Path,
            ["DUBURL_PROVIDER_STORE"] = store,
            ["PROVISION_TEST_URL"] = null
        };
        var result = await CliWorkspace.RunWithEnvironment(environment, ["contract", "provision", source,
            "--target-env", "PROVISION_TEST_URL", "--dialect", "sqlite", "--dry-run",
            .. mode is null ? [] : new[] { mode }]);

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.Zero, result.Error);
            Assert.That(result.Output.Contains("CREATE TABLE", StringComparison.OrdinalIgnoreCase), Is.EqualTo(schema));
            Assert.That(result.Output.Contains("Load data for asset 'customers'.", StringComparison.Ordinal), Is.EqualTo(data));
            Assert.That(Directory.Exists(store), Is.False);
        });
    }

    [Test]
    public async Task Dry_run_defers_database_source_url_and_token_selectors()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("datapackage.json", """
            {"name":"sample","resources":[
              {"name":"customers","connection":"sqlite://./missing-one.db",
               "dialect":{"table":"customers"},"schema":{"fields":[{"name":"id","type":"integer"}]}},
              {"name":"orders","connection":"mssql://invalid.example/missing-two",
               "dialect":{"table":"orders"},"schema":{"fields":[{"name":"id","type":"integer"}]}}
            ]}
            """);
        var endpoints = ContractDocument.Load(source).Contract.Endpoints;
        var environment = new Dictionary<string, string?>
        {
            ["PACKATA_CONFIG_HOME"] = workspace.Path,
            ["DUBURL_PROVIDER_STORE"] = Path.Combine(workspace.Path, "uncreated-store"),
            ["PROVISION_TEST_SOURCE_A"] = null,
            ["PROVISION_TEST_SOURCE_B"] = null,
            ["PROVISION_TEST_TOKEN_FILE"] = null
        };
        var result = await CliWorkspace.RunWithEnvironment(environment, "contract", "provision", source,
            "--target", "sqlite://./never-created.db", "--dry-run",
            "--connection-env", $"{endpoints[0].Id}=PROVISION_TEST_SOURCE_A",
            "--connection-env", $"{endpoints[1].Id}=PROVISION_TEST_SOURCE_B",
            "--access-token-file-env", $"{endpoints[1].Id}=PROVISION_TEST_TOKEN_FILE");

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.Zero, result.Error);
            Assert.That(result.Output, Does.Contain("Load data for asset 'customers'.").And.Contain("Load data for asset 'orders'."));
            Assert.That(result.Error, Is.Empty);
            Assert.That(Directory.Exists(environment["DUBURL_PROVIDER_STORE"]), Is.False);
        });
    }

    [Test]
    public async Task Replacement_without_confirmation_stops_before_resolving_the_target()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("datapackage.json", Contract);
        var environment = new Dictionary<string, string?> { ["PROVISION_TEST_URL"] = null };
        var result = await CliWorkspace.RunWithEnvironment(environment, "contract", "provision", source,
            "--target-env", "PROVISION_TEST_URL", "--dialect", "sqlite", "--replace");

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(2));
            Assert.That(result.Error, Does.Contain("DROP TABLE").And.Contain("--yes"));
            Assert.That(result.Error, Does.Not.Contain("variable is missing"));
        });
    }

    [Test]
    public async Task Target_options_are_exclusive_and_parser_errors_do_not_echo_inputs()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("datapackage.json", Contract);
        var conflict = await CliWorkspace.Run("contract", "provision", source, "--target", "sqlite://./target.db",
            "--target-env", "PROVISION_TEST_URL");
        var typo = await CliWorkspace.Run("contract", "provision", source, "--target", "sqlite://./target.db",
            "--unknown=synthetic-secret");

        Assert.Multiple(() =>
        {
            Assert.That(conflict.ExitCode, Is.EqualTo(2));
            Assert.That(conflict.Error, Does.Contain("exactly one"));
            Assert.That(typo.ExitCode, Is.EqualTo(2));
            Assert.That(typo.Error, Does.Not.Contain("synthetic-secret"));
        });
    }

    [Test]
    public async Task Target_failure_has_stage_context_and_keeps_url_credentials_out_of_output()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("datapackage.json", Contract);
        var environment = new Dictionary<string, string?>
        {
            ["PACKATA_CONFIG_HOME"] = workspace.Path,
            ["DUBURL_PROVIDER_STORE"] = Path.Combine(workspace.Path, "uncreated-store"),
            ["PROVISION_TEST_URL"] = "postgresql://sample-user:sample-password@invalid.example/data?token=sample-token"
        };
        var result = await CliWorkspace.RunWithEnvironment(environment, "contract", "provision", source,
            "--target-env", "PROVISION_TEST_URL", "--dialect", "postgresql", "--schema-only");

        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(3), result.Error);
            Assert.That(result.Error, Does.Contain("target configuration").And.Contain("installed connector"));
            Assert.That(result.Output + result.Error, Does.Not.Contain("sample-user").And.Not.Contain("sample-password")
                .And.Not.Contain("sample-token").And.Not.Contain("invalid.example"));
            Assert.That(Directory.Exists(environment["DUBURL_PROVIDER_STORE"]), Is.False);
        });
    }
}
