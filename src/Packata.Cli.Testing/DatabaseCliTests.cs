using System.Data;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using DubUrl;
using DubUrl.BulkCopy;
using DubUrl.Core.ProviderPacks;
using DubUrl.Mapping;
using DubUrl.Provider.SqlServer.Sql;
using DubUrl.Provider.Sqlite.Mapping;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Moq;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Provisioners.Database;

namespace Packata.Cli.Testing;

[TestFixture]
public sealed class DatabaseCliTests
{
    private string _root = null!;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private CliConfiguration Configuration => new(Path.Combine(_root, "config.json"), _ => null);

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    [Test]
    public async Task Provision_automatically_negotiates_Arrow_with_an_installed_DuckDB_ADBC_connector()
    {
        var archivePath = Environment.GetEnvironmentVariable("PACKATA_DUCKDB_ADBC_CONNECTOR_ARCHIVE");
        var catalogPath = Environment.GetEnvironmentVariable("PACKATA_DUCKDB_ADBC_CONNECTOR_CATALOG");
        if (string.IsNullOrWhiteSpace(archivePath) || string.IsNullOrWhiteSpace(catalogPath))
            Assert.Ignore("Supply a compatible DuckDB ADBC connector archive and catalog to exercise the installed-provider boundary.");

        Configuration.Set("connectors.catalog", catalogPath!);
        Configuration.Set("connectors.store", Path.Combine(_root, "store"));
        Configuration.Set("connectors.offline", "true");
        var entry = Configuration.Catalog().Entries.Single(item => item.Provider == "duckdb-adbc");
        await using (var archive = File.OpenRead(archivePath!))
            await Configuration.Store.InstallAsync(entry, archive);

        var source = Path.Combine(_root, "datapackage.json");
        File.WriteAllText(source, """
            {"name":"sample","resources":[
              {"name":"destination","connection":"adbc+duckdb://./source.duckdb",
               "dialect":{"table":"source_table"},"schema":{"fields":[
                 {"name":"id","type":"integer"},{"name":"label","type":"string"}]}}
            ]}
            """);
        await using (var database = new DuckDB.NET.Data.DuckDBConnection($"DataSource={Path.Combine(_root, "source.duckdb")}"))
        {
            await database.OpenAsync();
            await using var command = database.CreateCommand();
            command.CommandText = "CREATE TABLE source_table AS SELECT i::BIGINT AS id, CASE WHEN i % 2 = 0 THEN NULL::VARCHAR ELSE 'value' END AS label FROM range(1100000) AS t(i)";
            await command.ExecuteNonQueryAsync();
        }
        var destinationPath = Path.Combine(_root, "destination.duckdb");
        await using (var database = new DuckDB.NET.Data.DuckDBConnection($"DataSource={destinationPath}"))
        {
            await database.OpenAsync();
            await using var command = database.CreateCommand();
            command.CommandText = "CREATE TABLE source_table(id BIGINT, label VARCHAR)";
            await command.ExecuteNonQueryAsync();
        }
        var driverDirectory = Path.Combine(AppContext.BaseDirectory, "runtimes",
            System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, "native");
        var result = RunInRoot(new() { ["ADBC_DRIVER_PATH"] = driverDirectory }, "contract", "provision", source,
            "--target", "adbc+duckdb://./destination.duckdb", "--data-only");
        Assert.That(result.ExitCode, Is.Zero, result.Error);
        await using var verification = new DuckDB.NET.Data.DuckDBConnection($"DataSource={destinationPath}");
        await verification.OpenAsync();
        await using var count = verification.CreateCommand();
        count.CommandText = "SELECT count(*) FROM source_table";
        Assert.That(await count.ExecuteScalarAsync(), Is.EqualTo(1100000L));
        count.CommandText = "SELECT count(*) FROM source_table WHERE label IS NULL";
        Assert.That(await count.ExecuteScalarAsync(), Is.EqualTo(550000L));
    }
    [Test]
    public async Task Provision_schema_only_keeps_existing_data_until_replacement_is_confirmed()
    {
        await InstallProvisioningConnector(standalone: true);
        var source = Path.Combine(_root, "datapackage.json");
        File.WriteAllText(source, ProvisionCommandTests.Contract);
        var target = TargetUrl();
        var created = Run("contract", "provision", source, "--target", target, "--schema-only",
            "--connection-env", "unused=UNSET_PROVISION_SOURCE");
        Assert.That(created.ExitCode, Is.Zero, created.Error);
        Assert.That(ExecuteTargetSql("INSERT INTO customers VALUES (42); SELECT COUNT(*) FROM customers"), Is.EqualTo(1L));

        var dryRun = Run("contract", "provision", source, "--target", target, "--schema-only", "--replace", "--dry-run");
        var declined = Run("contract", "provision", source, "--target", target, "--schema-only", "--replace");
        Assert.That(dryRun.ExitCode, Is.Zero, dryRun.Error);
        Assert.That(declined.ExitCode, Is.EqualTo(2), declined.Error);
        Assert.That(ExecuteTargetSql("SELECT COUNT(*) FROM customers"), Is.EqualTo(1L));

        var replaced = Run("contract", "provision", source, "--target", target, "--schema-only", "--replace", "--yes");
        Assert.Multiple(() =>
        {
            Assert.That(replaced.ExitCode, Is.Zero, replaced.Error);
            Assert.That(replaced.Error, Is.EqualTo(dryRun.Output));
            Assert.That(ExecuteTargetSql("SELECT COUNT(*) FROM customers"), Is.EqualTo(0L));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Provision_loads_bound_assets_from_independent_source_overrides(bool dataOnly)
    {
        await InstallProvisioningConnector();
        var source = Path.Combine(_root, "datapackage.json");
        File.WriteAllText(source, """
            {"name":"sample","resources":[
              {"name":"customers","connection":"sqlite://./unused-one.db",
               "dialect":{"table":"customers","namespace":"main"},"schema":{"fields":[{"name":"id","type":"integer"}]}},
              {"name":"orders","connection":"sqlite://./unused-two.db",
               "dialect":{"table":"orders","namespace":"main"},"schema":{"fields":[{"name":"id","type":"integer"}]}}
            ]}
            """);
        var endpoints = ContractDocument.Load(source).Contract.Endpoints;
        var environment = new[] { "PROVISION_A_" + Guid.NewGuid().ToString("N"), "PROVISION_B_" + Guid.NewGuid().ToString("N") };
        Environment.SetEnvironmentVariable(environment[0], "sqlite://./first.db?Pooling=false");
        Environment.SetEnvironmentVariable(environment[1], "sqlite://./second.db?Pooling=false");
        try
        {
            ExecuteSql("first.db", "CREATE TABLE customers (id INTEGER); INSERT INTO customers VALUES (17)");
            ExecuteSql("second.db", "CREATE TABLE orders (id INTEGER); INSERT INTO orders VALUES (29)");
            if (dataOnly)
                ExecuteTargetSql("CREATE TABLE customers (id INTEGER); CREATE TABLE orders (id INTEGER); INSERT INTO customers VALUES (11)");

            var command = ProvisionWithBulkCopy((table, reader) =>
            {
                var name = table.Trim('"', '[', ']');
                Assert.That(name, Is.AnyOf("customers", "orders"));
                Assert.That(reader.Read(), Is.True);
                ExecuteTargetSql($"INSERT INTO {name} VALUES ({reader.GetInt64(0)})");
                Assert.That(reader.Read(), Is.False);
            }, out var bulk);
            var exitCode = await command.RunAsync(new ProvisionSettings
            {
                Source = source, Target = TargetUrl(), DataOnly = dataOnly,
                ConnectionEnvironment = endpoints.Select((endpoint, index) => $"{endpoint.Id}={environment[index]}").ToArray()
            }, CancellationToken.None);

            Assert.That(exitCode, Is.Zero);
            Assert.That(ExecuteTargetSql("SELECT SUM(id) FROM customers"), Is.EqualTo(dataOnly ? 28L : 17L));
            Assert.That(ExecuteTargetSql("SELECT SUM(id) FROM orders"), Is.EqualTo(29L));
            bulk.Verify(engine => engine.Write(It.IsAny<string>(), It.IsAny<IDataReader>()), Times.Exactly(2));
        }
        finally
        {
            foreach (var variable in environment) Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public async Task Provision_reports_an_asset_without_driver_details_on_failure_or_cancellation(bool cancel)
    {
        await InstallProvisioningConnector();
        File.WriteAllText(Path.Combine(_root, "missing.csv"), "id\n1\n");
        var source = Path.Combine(_root, "datapackage.json");
        File.WriteAllText(source, ProvisionCommandTests.Contract);
        using var cancellation = new CancellationTokenSource();
        var command = ProvisionWithBulkCopy((_, _) =>
        {
            if (cancel) cancellation.Cancel();
            else throw new InvalidOperationException("driver reported synthetic-credential");
        }, out _);
        using var error = new StringWriter();
        var original = Console.Error;
        Console.SetError(error);
        try
        {
            var exit = await command.RunAsync(new ProvisionSettings { Source = source, Target = TargetUrl(), DataOnly = true },
                cancellation.Token);
            Assert.Multiple(() =>
            {
                Assert.That(exit, Is.EqualTo(cancel ? 130 : 3));
                Assert.That(error.ToString(), Does.Contain("data loading, asset 'customers'").And.Not.Contain("synthetic-credential"));
            });
        }
        finally { Console.SetError(original); }
    }

    private async Task InstallProvisioningConnector(bool standalone = false)
    {
        var pack = ConfigurePack(standalone: standalone);
        using var connectors = new CliConnectors(Configuration, new HttpClient(new Downloads(pack.Bytes)));
        await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
    }

    private string TargetUrl()
        => "sqlite://./" + Path.GetRelativePath(Directory.GetCurrentDirectory(), Path.Combine(_root, "target.db")).Replace('\\', '/')
            + "?Pooling=false";

    private object? ExecuteTargetSql(string sql) => ExecuteSql("target.db", sql);

    private object? ExecuteSql(string file, string sql)
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root, file) + ";Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private ProvisionCommand ProvisionWithBulkCopy(Action<string, IDataReader> write, out Mock<IBulkCopyEngine> bulk)
    {
        bulk = new();
        bulk.Setup(engine => engine.Write(It.IsAny<string>(), It.IsAny<IDataReader>())).Callback(write);
        var factory = new Mock<BulkCopyEngineFactory>();
        factory.Setup(engine => engine.Create(It.IsAny<ConnectionUrl>())).Returns(bulk.Object);
        return new(Configuration, (connection, readers) => new ProvisionerWithBulkCopy(connection, readers!, factory.Object));
    }

    private sealed class ProvisionerWithBulkCopy(ConnectionUrl connection, IDataEndpointReaderFactory readers,
        BulkCopyEngineFactory bulk) : DubUrlProvisioner(connection, bulkCopyEngineFactory: bulk,
        readerFactory: readers, capabilities: new ProvisioningCapabilities());

    private sealed class ProvisioningCapabilities : IDatabaseOperationCapabilities
    {
        public DatabaseOperationSupport GetSupport(ConnectionUrl connection) => new(true, true, true);
    }

    [Test]
    public void Configuration_defaults_persistence_origins_environment_and_unset()
    {
        var configuration = Configuration;
        Assert.That(configuration.Offline, Is.False);
        Assert.That(configuration.Get("connectors.catalog").Value, Is.EqualTo("bundled"));
        configuration.Set("connectors.offline", "true");
        configuration.Set("connectors.store", "relative-store");
        configuration.Set("connectors.preferred.postgresql", "postgresql-npgsql");
        var reloaded = Configuration;
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Offline, Is.True);
            Assert.That(reloaded.Get("connectors.store").Value, Is.EqualTo(Path.GetFullPath("relative-store")));
            Assert.That(reloaded.Get("connectors.offline").Origin, Is.EqualTo("user"));
            Assert.That(reloaded.Preferences()["postgresql"], Is.EqualTo("postgresql-npgsql"));
        });
        var environment = new CliConfiguration(Path.Combine(_root, "config.json"),
            key => key == "DUBURL_PROVIDER_STORE" ? Path.Combine(_root, "environment") : null);
        Assert.That(environment.Get("connectors.store").Origin, Is.EqualTo("environment:DUBURL_PROVIDER_STORE"));
        Assert.That(environment.Get("connectors.store").UserValue, Is.EqualTo(Path.GetFullPath("relative-store")));
        configuration.Unset("connectors.offline");
        Assert.That(Configuration.Offline, Is.False);
        Assert.That(Configuration.Get("connectors.offline").Origin, Is.EqualTo("default"));
        Assert.That(Directory.GetFiles(_root, "*.tmp"), Is.Empty);
    }

    [TestCase("unknown", "value")]
    [TestCase("connectors.offline", "yes")]
    [TestCase("connectors.store", "https://user:secret@example.test/private")]
    [TestCase("connectors.preferred.postgresql", "https://secret")]
    [TestCase("connectors.preferred.", "sqlite-native")]
    public void Invalid_settings_are_rejected_without_persisting_or_echoing_values(string key, string value)
    {
        var error = Assert.Throws<CliException>(() => Configuration.Set(key, value));
        Assert.That(error!.Message, Does.Not.Contain(value));
        Assert.That(File.Exists(Path.Combine(_root, "config.json")), Is.False);
    }

    [Test]
    public void Config_actions_work_across_processes_and_json_reports_effective_settings()
    {
        Assert.That(Run("config", "set", "connectors.offline", "true").ExitCode, Is.Zero);
        var get = Run("config", "get", "connectors.offline", "--output-format", "json");
        using var json = JsonDocument.Parse(get.Output);
        Assert.That(json.RootElement[0].GetProperty("value").GetBoolean(), Is.True);
        Assert.That(json.RootElement[0].GetProperty("origin").GetString(), Is.EqualTo("user"));
        Assert.That(get.Error, Is.Empty);
        Assert.That(Run("config", "list").Output, Does.Contain("connectors.catalog").And.Contain("connectors.store"));
        Assert.That(Run("config", "unset", "connectors.offline").ExitCode, Is.Zero);
        Assert.That(Run("config", "get", "connectors.offline").Output, Does.Contain("False").And.Contain("default"));
    }

    [TestCase("schema")]
    [TestCase("config")]
    [TestCase("connector")]
    public void Bare_subjects_show_help(string subject)
    {
        var result = Run(subject);
        Assert.That(result.ExitCode, Is.Zero);
        Assert.That(result.Output, Does.Contain("COMMANDS"));
    }

    [Test]
    public void Connector_discovery_is_local_filterable_and_does_not_create_a_store()
    {
        Configuration.Set("connectors.store", Path.Combine(_root, "store"));
        using var handler = new Downloads([]) { Fail = true };
        using var connectors = new CliConnectors(Configuration, new HttpClient(handler));
        var ducks = connectors.List("duckdb");
        Assert.That(ducks, Is.Not.Empty);
        Assert.That(ducks.All(info => info.Schemes.Contains("duckdb")), Is.True);
        Assert.That(connectors.Show(ducks[0].Id)[0].Loaded, Is.Null);
        Assert.That(handler.Count, Is.Zero);
        Assert.That(Directory.Exists(Path.Combine(_root, "store")), Is.False);
        var result = Run("connector", "list", "--scheme", "duckdb", "--output-format", "json");
        using var document = JsonDocument.Parse(result.Output);
        Assert.That(document.RootElement.GetArrayLength(), Is.EqualTo(ducks.Count));
        Assert.That(result.Error, Is.Empty);
    }

    [Test]
    public void Connector_text_views_and_verbose_json_work_in_a_redirected_process()
    {
        Configuration.Set("connectors.store", Path.Combine(_root, "store"));
        var compact = Run("connector", "list", "--scheme", "duckdb");
        var detailed = Run("connector", "list", "--scheme", "duckdb", "--verbose");
        var shown = Run("connector", "show", "duckdb-native");
        var json = Run("connector", "list", "--scheme", "duckdb", "--output-format", "json");
        var verboseJson = Run("connector", "list", "--scheme", "duckdb", "--verbose", "--output-format", "json");
        var help = Run("connector", "list", "--help");
        Assert.Multiple(() =>
        {
            foreach (var result in new[] { compact, detailed, shown, json, verboseJson, help })
            {
                Assert.That(result.ExitCode, Is.Zero, result.Error);
                Assert.That(result.Error, Is.Empty);
                Assert.That(result.Output, Does.Not.Contain('\u001b'));
            }
            Assert.That(compact.Output, Does.Contain("CONNECTOR").And.Contain("Not installed").And.Not.Contain("Aliases"));
            Assert.That(detailed.Output, Does.Contain("Aliases").And.Contain("API range").And.Contain("Dependencies"));
            Assert.That(shown.Output, Does.Contain("duckdb-native · 0.78.0").And.Contain("Aliases"));
            Assert.That(verboseJson.Output, Is.EqualTo(json.Output));
            Assert.That(help.Output, Does.Contain("--verbose"));
            Assert.That(Directory.Exists(Path.Combine(_root, "store")), Is.False);
        });
        using var document = JsonDocument.Parse(json.Output);
        Assert.That(document.RootElement[0].GetProperty("loaded").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(document.RootElement[0].GetProperty("prerequisites").GetString(), Does.Contain("Current runtime:"));
    }

    [Test]
    public void Bundled_catalog_contains_pinned_distributions_without_loading_or_installing_connectors()
    {
        Configuration.Set("connectors.store", Path.Combine(_root, "store"));
        var catalog = Configuration.Catalog();
        Assert.That(catalog.Entries, Is.Not.Empty);
        Assert.That(catalog.Entries.All(entry => entry.Version == "0.78.0"), Is.True);
        using var connectors = new CliConnectors(Configuration);
        Assert.That(connectors.List().All(entry => entry.DownloadAvailable), Is.True);
        Assert.That(catalog.Entries.All(entry => entry.DownloadUri?.Scheme == "https"
            && entry.Sha256?.Length == 64 && entry.Sha256.All(Uri.IsHexDigit)), Is.True);
    }

    [Test]
    public async Task Discovery_preserves_installed_only_versions_and_exposes_unhealthy_assets_without_mutating_configuration()
    {
        var pack = ConfigurePack();
        using (var connectors = new CliConnectors(Configuration, new HttpClient(new Downloads(pack.Bytes))))
            await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
        File.WriteAllText(Path.Combine(_root, "catalog.json"), JsonSerializer.Serialize(new ProviderPackCatalogDocument(2, []), Json));
        var original = File.ReadAllText(Path.Combine(_root, "config.json"));
        using var discovery = new CliConnectors(Configuration);
        var installed = discovery.Show(pack.Entry.Provider).Single();
        Assert.That(installed.Installed, Is.True);
        Assert.That(installed.Listed, Is.False);
        var packPath = Configuration.Store.Inspect().Single().InstallPath;
        File.Delete(Path.Combine(packPath, pack.Entry.Assembly));
        Assert.That(discovery.Show(pack.Entry.Provider).Single().Unhealthy, Is.True);
        Assert.That(File.ReadAllText(Path.Combine(_root, "config.json")), Is.EqualTo(original));
    }

    [Test]
    public async Task Install_is_idempotent_and_an_offline_command_can_infer_the_installed_database()
    {
        var pack = ConfigurePack(standalone: true);
        using var handler = new Downloads(pack.Bytes);
        var configuration = Configuration;
        using (var connectors = new CliConnectors(configuration, new HttpClient(handler)))
        {
            var installed = await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
            Assert.That(installed.Active, Is.True);
            configuration.Set("connectors.offline", "true");
            await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
            Assert.That(handler.Count, Is.EqualTo(1));
        }
        Seed();
        var source = WriteContract();
        var result = Run("schema", "infer", source, "--asset", "customers", "--output", Path.Combine(_root, "enriched.yaml"));
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        Assert.That(result.Output, Does.Contain("integer"));
        Assert.That(result.Error, Is.Empty);
        Assert.That(Run("schema", "infer", source, "--asset", "customers").ExitCode, Is.Zero);
        var preview = Run("data", "preview", source, "--asset", "customers", "--output-format", "json");
        Assert.That(preview.ExitCode, Is.Zero, preview.Output + preview.Error);
        using var previewJson = JsonDocument.Parse(preview.Output);
        Assert.That(previewJson.RootElement.GetProperty("rows")[0][0].GetInt64(), Is.EqualTo(42));
    }

    [Test]
    [Explicit("Downloads the pinned SQLite connector from the public DubUrl GitHub Release into an isolated store.")]
    public void Published_catalog_acquires_sqlite_on_first_inference_and_reuses_it_for_offline_preview()
    {
        Configuration.Set("connectors.store", Path.Combine(_root, "published-store"));
        Seed();
        var source = WriteContract();
        var inference = Run("schema", "infer", source, "--asset", "customers");
        Assert.That(inference.ExitCode, Is.Zero, inference.Output + inference.Error);
        Assert.That(inference.Error, Does.Contain("Acquiring connector sqlite-microsoft"));
        var installed = Configuration.Store.Inspect().Single();
        Assert.That(installed.Manifest.Version, Is.EqualTo("0.78.0"));
        Configuration.Set("connectors.offline", "true");
        var preview = Run("data", "preview", source, "--asset", "customers", "--output-format", "json");
        Assert.That(preview.ExitCode, Is.Zero, preview.Output + preview.Error);
        using var rows = JsonDocument.Parse(preview.Output);
        Assert.That(rows.RootElement.GetProperty("rows")[0][0].GetInt64(), Is.EqualTo(42));
        Assert.That(preview.Error, Is.Empty);
        Assert.That(Run("connector", "install", "sqlite-microsoft").ExitCode, Is.Zero);
    }

    [Test]
    public async Task First_inference_resolution_acquires_once_and_publishes_the_provider_in_process()
    {
        var pack = ConfigurePack();
        using var handler = new Downloads(pack.Bytes);
        Seed();
        var document = ContractDocument.Load(WriteContract());
        using var database = new CliDatabase(Configuration, _root, document.Contract.Endpoints, [], [], new HttpClient(handler));
        var resolved = await database.ResolveAsync(document.Contract.Endpoints.Single(), CancellationToken.None);
        var result = await new Packata.ResourceReaders.Database.DatabaseDataContractInference().InferAsync(resolved);
        Assert.That(result.RequireContract().Assets, Has.Count.EqualTo(1));
        await database.ResolveAsync(document.Contract.Endpoints.Single(), CancellationToken.None);
        var asset = document.Contract.Assets.Single();
        using var reader = await database.CreateReaders().OpenAsync(new DataEndpointReadRequest(
            document.Contract.Endpoints.Single(), asset.Schema, asset.EndpointBindings.Single().AssetPath));
        Assert.That(reader.Read(), Is.True);
        Assert.That(Convert.ToInt64(reader[0]), Is.EqualTo(42));
        Assert.That(handler.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Offline_missing_unknown_and_cancelled_installations_never_download()
    {
        var pack = ConfigurePack();
        Configuration.Set("connectors.offline", "true");
        using var handler = new Downloads(pack.Bytes);
        using var connectors = new CliConnectors(Configuration, new HttpClient(handler));
        Assert.Throws<CliException>(() => connectors.Show("unknown"));
        await Assert.ThrowsAsync<CliException>(async () => await connectors.InstallAsync("unknown", CancellationToken.None));
        var error = await Assert.ThrowsAsync<CliException>(async () => await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None));
        Assert.That(error!.Message, Does.Contain("connector-offline"));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await connectors.InstallAsync(pack.Entry.Provider, cancellation.Token));
        Assert.That(handler.Count, Is.Zero);
        var result = Run("schema", "infer", WriteContract(), "--asset", "customers");
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Error, Does.Contain("connector-offline"));
        var preview = Run("data", "preview", WriteContract(), "--asset", "customers");
        Assert.That(preview.ExitCode, Is.Not.Zero);
        Assert.That(preview.Error, Does.Contain("connector-offline"));
    }

    [Test]
    public async Task Ambiguous_selection_and_invalid_preferences_fail_before_download_and_override_selects_one_connector()
    {
        var pack = ConfigurePack();
        var first = pack.Entry with { Aliases = [] };
        var second = first with { Provider = "sqlite-alternative" };
        File.WriteAllText(Path.Combine(_root, "catalog.json"), JsonSerializer.Serialize(new ProviderPackCatalogDocument(2, [first, second]), Json));
        var document = ContractDocument.Load(WriteContract());
        using var handler = new Downloads(pack.Bytes);
        using (var database = new CliDatabase(Configuration, _root, document.Contract.Endpoints, [], [], new HttpClient(handler, false)))
        {
            var error = await Assert.ThrowsAsync<Packata.Database.DatabaseConnectionException>(async () =>
                await database.ResolveAsync(document.Contract.Endpoints.Single(), CancellationToken.None));
            Assert.That(error!.Code, Is.EqualTo("connector-ambiguous"));
        }
        Configuration.Set("connectors.preferred.sqlite", "unknown");
        using (var database = new CliDatabase(Configuration, _root, document.Contract.Endpoints, [], [], new HttpClient(handler, false)))
        {
            var error = await Assert.ThrowsAsync<Packata.Database.DatabaseConnectionException>(async () =>
                await database.ResolveAsync(document.Contract.Endpoints.Single(), CancellationToken.None));
            Assert.That(error!.Code, Is.EqualTo("connector-preference-invalid"));
        }
        Assert.That(handler.Count, Is.Zero);
        using var selected = new CliDatabase(Configuration, _root, document.Contract.Endpoints,
            ["sqlite=sqlite-native"], [], new HttpClient(handler, false));
        await selected.ResolveAsync(document.Contract.Endpoints.Single(), CancellationToken.None);
        Assert.That(handler.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task Runtime_environment_override_changes_the_connection_without_persisting_it()
    {
        var pack = ConfigurePack(standalone: true);
        using (var connectors = new CliConnectors(Configuration, new HttpClient(new Downloads(pack.Bytes))))
            await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
        Configuration.Set("connectors.offline", "true");
        Seed();
        File.Move(Path.Combine(_root, "warehouse.db"), Path.Combine(_root, "runtime.db"));
        var source = WriteContract();
        var document = ContractDocument.Load(source);
        var endpoint = document.Contract.Endpoints.Single().Id;
        var output = Path.Combine(_root, "enriched.json");
        var result = RunWithEnvironment(new() { ["PACKATA_TEST_DATABASE_URL"] = "sqlite://./runtime.db?Pooling=false" },
            "schema", "infer", source, "--asset", "customers", "--connection-env", endpoint + "=PACKATA_TEST_DATABASE_URL", "--output", output);
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        Assert.That(File.ReadAllText(output), Does.Contain("warehouse.db").And.Not.Contain("runtime.db"));
        Assert.That(result.Output + result.Error, Does.Not.Contain("runtime.db"));
        Assert.That(File.ReadAllText(Path.Combine(_root, "config.json")), Does.Not.Contain("runtime.db"));
        var preview = RunWithEnvironment(new() { ["PACKATA_TEST_DATABASE_URL"] = "sqlite://./runtime.db?Pooling=false" },
            "data", "preview", source, "--asset", "customers", "--connection-env", endpoint + "=PACKATA_TEST_DATABASE_URL", "--output-format", "json");
        Assert.That(preview.ExitCode, Is.Zero, preview.Output + preview.Error);
        Assert.That(preview.Output + preview.Error, Does.Not.Contain("runtime.db"));
    }

    [Test]
    public async Task Direct_database_inference_writes_valid_reusable_descriptors_without_runtime_options()
    {
        var pack = ConfigurePack(standalone: true);
        using (var connectors = new CliConnectors(Configuration, new HttpClient(new Downloads(pack.Bytes))))
            await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
        Configuration.Set("connectors.offline", "true");
        Seed();
        using (var database = new SqliteConnection("Data Source=" + Path.Combine(_root, "warehouse.db") + ";Pooling=false"))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "CREATE VIEW customer_ids AS SELECT id FROM customers";
            command.ExecuteNonQuery();
        }

        var environment = new Dictionary<string, string>
        {
            ["PACKATA_DIRECT_URL"] = "sqlite://./warehouse.db?Pooling=false"
        };
        foreach (var (format, name) in new[] { ("odcs", "contract.yaml"), ("datapackage", "datapackage.json") })
        {
            var target = Path.Combine(_root, "generated", name);
            var result = RunInRoot(environment, "schema", "infer", "--table", "customers", "--schema", "main",
                "--connection-env", "PACKATA_DIRECT_URL", "--output", target, "--output-format", format);
            Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
            Assert.That(result.Output + result.Error, Does.Not.Contain("Pooling"));
            var content = File.ReadAllText(target);
            Assert.That(content, Does.Not.Contain("Pooling").And.Not.Contain("PACKATA_DIRECT_URL"));
            Assert.That(Packata.Application.Validation.DescriptorValidation.Validate(content, format).Valid, Is.True);
            using var document = ContractDocument.Load(target);
            Assert.That(document.Contract.Endpoints.Single().Kind, Is.EqualTo(EndpointKind.Database));
            Assert.That(document.Contract.Assets.Single().Schema!.PrimaryKey, Is.EqualTo(new[] { "id" }));
            var again = Run("schema", "infer", target, "--asset", "dataset");
            Assert.That(again.ExitCode, Is.Zero, again.Output + again.Error);
            // Use the absolute binding from ODCS as the runtime source for the Data Package.
            environment["PACKATA_DIRECT_URL"] = ((ConnectionLocation)document.Contract.Endpoints.Single().Location).ConnectionUrl! + "?Pooling=false";
        }

        var view = RunInRoot(environment, "schema", "infer", "--table", "main.customer_ids", "--connection-env", "PACKATA_DIRECT_URL");
        Assert.That(view.ExitCode, Is.Zero, view.Output + view.Error);
        Assert.That(view.Output, Does.Contain("customer_ids").And.Contain("integer").And.Not.Contain("Pooling"));
        var missing = RunInRoot(environment, "schema", "infer", "--table", "customers", "--schema", "missing",
            "--connection-env", "PACKATA_DIRECT_URL");
        Assert.That(missing.ExitCode, Is.EqualTo(1));
        Assert.That(missing.Error, Does.Contain("database object was not found"));
    }

    [Test]
    public void Canonical_and_legacy_inference_commands_have_equivalent_results_and_file_reads_ignore_connector_configuration()
    {
        File.WriteAllText(Path.Combine(_root, "config.json"), "invalid configuration");
        var source = Path.Combine(_root, "csv.json");
        File.WriteAllText(source, """{"name":"sample","resources":[{"name":"customers","path":"customers.csv","format":"csv","dialect":{"header":true}}]}""");
        File.WriteAllText(Path.Combine(_root, "customers.csv"), "id,name\r\n1,Alice\r\n");
        var canonical = Run("schema", "infer", source, "--asset", "customers");
        var legacy = Run("infer", source, "--asset", "customers");
        Assert.That(canonical.ExitCode, Is.Zero, canonical.Output + canonical.Error);
        Assert.That(legacy, Is.EqualTo(canonical));
        var preview = Run("data", "preview", source, "--asset", "customers", "--output-format", "json");
        Assert.That(preview.ExitCode, Is.Zero, preview.Output + preview.Error);
    }

    [Test]
    public async Task Integrity_and_download_failures_are_redacted()
    {
        var pack = ConfigurePack();
        using var handler = new Downloads(pack.Bytes) { Fail = true };
        using var connectors = new CliConnectors(Configuration, new HttpClient(handler));
        var error = await Assert.ThrowsAsync<CliException>(async () => await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None));
        Assert.That(error!.Message, Does.Contain("connector-download-failed").And.Not.Contain("secret"));
        using var bad = new CliConnectors(Configuration, new HttpClient(new Downloads([1, 2, 3])));
        var integrity = await Assert.ThrowsAsync<CliException>(async () => await bad.InstallAsync(pack.Entry.Provider, CancellationToken.None));
        Assert.That(integrity!.Message, Does.Contain("pack-integrity"));
    }

    [Test]
    public void Runtime_overrides_validate_endpoints_variables_and_duplicates_without_echoing_connection_material()
    {
        var endpoint = ContractDocument.Load(WriteContract()).Contract.Endpoints.Single();
        var key = endpoint.Id;
        var overrides = CliDatabase.ResolveOverrides([endpoint], [key + "=URL"], _ => "sqlite://user:secret@localhost/data.db");
        Assert.That(overrides, Contains.Key(key));
        Assert.Throws<CliException>(() => CliDatabase.ResolveOverrides([endpoint], [key + "=URL"], _ => null));
        Assert.Throws<CliException>(() => CliDatabase.ResolveOverrides([endpoint], ["missing=URL"], _ => "secret"));
        Assert.Throws<CliException>(() => CliDatabase.ResolveOverrides([endpoint], [key + "=URL", key + "=OTHER"], _ => "secret"));
        var error = Assert.Throws<CliException>(() => CliDatabase.ResolveOverrides([endpoint], [key + "=URL"], _ => "secret"));
        Assert.That(error!.Message, Does.Not.Contain("secret"));
    }

    [TestCase("data", "preview")]
    [TestCase("schema", "infer")]
    public async Task Token_file_cli_validates_endpoint_environment_provider_and_conflicts(string command, string subcommand)
    {
        var source = WriteContract();
        var endpoint = ContractDocument.Load(source).Contract.Endpoints.Single().Id;
        var sqlite = ConfigurePack(standalone: true);
        var sqlServer = ConfigurePack(sqlServer: true);
        var catalog = Path.Combine(_root, "catalog.json");
        File.WriteAllText(catalog, JsonSerializer.Serialize(new ProviderPackCatalogDocument(2, [sqlite.Entry, sqlServer.Entry]), Json));
        using (var connectors = new CliConnectors(Configuration, new HttpClient(new Downloads(sqlite.Bytes))))
            await connectors.InstallAsync(sqlite.Entry.Provider, CancellationToken.None);
        using (var connectors = new CliConnectors(Configuration, new HttpClient(new Downloads(sqlServer.Bytes))))
            await connectors.InstallAsync(sqlServer.Entry.Provider, CancellationToken.None);
        Configuration.Set("connectors.offline", "true");

        const string privatePath = "private-token-file.json";
        const string privateValue = "private-authentication-setting";
        var environment = new Dictionary<string, string> { ["PACKATA_TEST_TOKEN_FILE"] = privatePath };
        var token = new[] { "--access-token-file-env", endpoint + "=PACKATA_TEST_TOKEN_FILE" };
        string[] commandLine = [command, subcommand, source, "--asset", "customers"];
        var invalidOverrides = new[]
        {
            (new[] { token[0], "unknown=PACKATA_TEST_TOKEN_FILE" }, "unique database endpoint"),
            (new[] { token[0], endpoint + "=PACKATA_TEST_MISSING_TOKEN_FILE" }, "missing or empty"),
            (token.Concat(token).ToArray(), "distinct KEY=VALUE pairs"),
            (token, "native SQL Server SqlClient connector")
        };
        foreach (var (arguments, message) in invalidOverrides)
            AssertFailure(RunWithEnvironment(environment, [.. commandLine, .. arguments]), message);

        foreach (var conflictingUrl in new[]
        {
            "mssql://localhost/warehouse?Authentication=" + privateValue,
            "mssql://localhost/warehouse?Integrated%20Security=true",
            $"mssql://user:{privateValue}@localhost/warehouse"
        })
        {
            environment["PACKATA_TEST_DATABASE_URL"] = conflictingUrl;
            AssertFailure(RunWithEnvironment(environment, [.. commandLine, .. token,
                "--connection-env", endpoint + "=PACKATA_TEST_DATABASE_URL"]), "conflicts with credentials");
        }
        Assert.That(File.ReadAllText(Path.Combine(_root, "config.json")), Does.Not.Contain(privatePath));
        Assert.That(File.ReadAllText(source), Does.Not.Contain(privatePath));

        static void AssertFailure((int ExitCode, string Output, string Error) result, string message)
        {
            Assert.That(result.ExitCode, Is.Not.Zero);
            Assert.That(result.Output + result.Error, Does.Contain(message)
                .And.Not.Contain(privatePath).And.Not.Contain(privateValue));
        }
    }

    [Test]
    public async Task SqlClient_callbacks_are_endpoint_scoped_and_read_rotated_credentials()
    {
        var pack = ConfigurePack(sqlServer: true);
        using (var connectors = new CliConnectors(Configuration, new HttpClient(new Downloads(pack.Bytes))))
            await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
        Configuration.Set("connectors.offline", "true");

        var first = ContractDocument.Load(WriteContract()).Contract.Endpoints.Single() with
        { Location = new ConnectionLocation("mssql", ConnectionUrl: "mssql://localhost/warehouse") };
        var second = first with { Id = "second" };
        var withoutToken = first with { Id = "without-token" };
        var firstPath = Path.Combine(_root, "first.json");
        var secondPath = Path.Combine(_root, "second.json");
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        WriteToken(firstPath, "first-token");
        WriteToken(secondPath, "second-token");
        DataEndpoint[] endpoints = [first, second, withoutToken];
        var overrides = CliDatabase.ResolveTokenOverrides(endpoints, [first.Id + "=FIRST", "second=SECOND"],
            name => name == "FIRST" ? firstPath : secondPath);
        using var database = new CliDatabase(Configuration, _root, endpoints, [], [], tokenOverrides: overrides);
        using var firstConnection = (SqlConnection)(await database.ResolveAsync(first, CancellationToken.None)).Connect();
        using var secondConnection = (SqlConnection)(await database.ResolveAsync(second, CancellationToken.None)).Connect();
        using var ordinaryConnection = (await database.ResolveAsync(withoutToken, CancellationToken.None)).Connect();

        var callback = firstConnection.AccessTokenCallback!;
        var initial = await callback(null!, CancellationToken.None);
        Assert.That(initial.AccessToken, Is.EqualTo("first-token"));
        Assert.That(initial.ExpiresOn, Is.EqualTo(expires));
        Assert.That(ordinaryConnection.GetType().GetProperty(nameof(SqlConnection.AccessTokenCallback))!.GetValue(ordinaryConnection), Is.Null);
        WriteToken(firstPath + ".next", "rotated-token");
        File.Move(firstPath + ".next", firstPath, overwrite: true);
        using var nextConnection = (SqlConnection)(await database.ResolveAsync(first, CancellationToken.None)).Connect();
        Assert.That(nextConnection.AccessTokenCallback, Is.SameAs(callback));
        Assert.That((await callback(null!, CancellationToken.None)).AccessToken, Is.EqualTo("rotated-token"));
        Assert.That((await secondConnection.AccessTokenCallback!(null!, CancellationToken.None)).AccessToken, Is.EqualTo("second-token"));

        File.WriteAllText(firstPath, """{"access_token":"invalid-token-fixture","expires_on":"missing-offset"}""");
        var error = await Assert.CatchAsync<SqlAuthenticationProviderException>(() => callback(null!, CancellationToken.None));
        Assert.That(error!.Message, Does.Contain("explicit offset").And.Not.Contain("invalid-token-fixture").And.Not.Contain(firstPath));

        void WriteToken(string path, string value) =>
            File.WriteAllText(path, JsonSerializer.Serialize(new { access_token = value, expires_on = expires }));
    }

    private (ConnectorDefinition Entry, byte[] Bytes) ConfigurePack(bool standalone = false, bool sqlServer = false)
    {
        var implementation = sqlServer ? typeof(TSqlDialect).Assembly : typeof(SqliteMapper).Assembly;
        var driver = sqlServer ? typeof(SqlClientFactory).Assembly : typeof(SqliteFactory).Assembly;
        var entry = new ConnectorDefinition
        {
            Provider = sqlServer ? "sqlserver-sqlclient" : "sqlite-native", Version = "1.0.0",
            Aliases = [sqlServer ? "sqlserver" : "sqlite"], DubUrlApiRange = "[0.60,1.0)",
            Assembly = Path.GetFileName(implementation.Location), ImplementationAssemblies = [Path.GetFileName(implementation.Location)],
            Driver = driver.GetName().Name!, DriverAssembly = Path.GetFileName(driver.Location),
            Databases = sqlServer ? [new("SQL Server", AttributeProviderModule.Discover([implementation])
                .Single(mapping => mapping.ProviderInvariantName == driver.GetName().Name).Aliases)] : [new("SQLite3", ["sqlite", "sq"])],
            TargetFrameworks = ["net8.0", "net9.0", "net10.0"], RuntimeIdentifiers = []
        };
        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, true))
        {
            using (var stream = zip.CreateEntry(ConnectorDefinition.FileName).Open()) JsonSerializer.Serialize(stream, entry, Json);
            using (var stream = zip.CreateEntry(entry.Assembly).Open()) stream.Write(File.ReadAllBytes(implementation.Location));
            using (var stream = zip.CreateEntry(entry.DriverAssembly).Open()) stream.Write(File.ReadAllBytes(driver.Location));
            // In-process fixtures borrow the test host's already initialized SQLite dependencies.
            // Subprocess fixtures carry the dependency closure, as a published connector does.
            if (standalone)
            {
                foreach (var dependency in Directory.GetFiles(AppContext.BaseDirectory, "SQLitePCLRaw.*.dll"))
                {
                    using var stream = zip.CreateEntry(Path.GetFileName(dependency)).Open();
                    stream.Write(File.ReadAllBytes(dependency));
                }
                var nativeRoot = Path.Combine(AppContext.BaseDirectory, "runtimes");
                foreach (var native in Directory.GetFiles(nativeRoot, "*e_sqlite3*", SearchOption.AllDirectories))
                {
                    using var stream = zip.CreateEntry(Path.GetRelativePath(AppContext.BaseDirectory, native).Replace('\\', '/')).Open();
                    stream.Write(File.ReadAllBytes(native));
                }
                using var graph = zip.CreateEntry(Path.ChangeExtension(entry.Assembly, ".deps.json")).Open();
                graph.Write(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Packata.Cli.Testing.deps.json")));
            }
        }
        var bytes = archive.ToArray();
        entry = entry with { DownloadUri = new($"https://catalog.test/{entry.Provider}.zip"), Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
        var path = Path.Combine(_root, "catalog.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new ProviderPackCatalogDocument(2, [entry]), Json));
        Configuration.Set("connectors.catalog", path);
        Configuration.Set("connectors.store", Path.Combine(_root, "store"));
        return (entry, bytes);
    }

    private void Seed()
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root, "warehouse.db") + ";Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE customers(id INTEGER NOT NULL PRIMARY KEY); INSERT INTO customers VALUES(42)";
        command.ExecuteNonQuery();
    }

    [Test]
    public async Task Sla_latency_pushes_its_half_open_timestamp_window_into_sqlite()
    {
        var pack = ConfigurePack(standalone: true);
        using (var connectors = new CliConnectors(Configuration, new HttpClient(new Downloads(pack.Bytes))))
            await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
        Configuration.Set("connectors.offline", "true");
        using var database = new SqliteConnection("Data Source=" + Path.Combine(_root, "warehouse.db") + ";Pooling=false");
        database.Open();
        using var command = database.CreateCommand();
        command.CommandText = """
            CREATE TABLE orders(event_at TEXT, delivered_at TEXT, extra TEXT);
            WITH RECURSIVE rows(n) AS (VALUES(1) UNION ALL SELECT n + 1 FROM rows WHERE n < 100001)
            INSERT INTO orders SELECT 'unreadable', '2026-11-27T09:59:59.9999999Z', NULL FROM rows;
            INSERT INTO orders VALUES
              ('2026-11-27T09:59:00Z', '2026-11-27T12:00:00+02:00', NULL),
              ('2026-11-28T09:52:59.9999999Z', '2026-11-28 07:59:59.9999999-02:00', NULL),
              ('unreadable', '2026-11-28 08:00:00-02:00', NULL),
              ('unreadable', '2026-11-28T10:00:00.0000001Z', NULL);
            """;
        command.ExecuteNonQuery();
        var source = Path.Combine(_root, "orders.odcs.yaml");
        File.WriteAllText(source, """
            apiVersion: v3.2.0
            kind: DataContract
            id: orders
            version: '1.0.0'
            status: active
            servers:
              - server: production
                type: custom
                database: warehouse.db
                endpointUrl: sqlite://./warehouse.db?Pooling=false
            schema:
              - name: orders
                physicalName: orders
                physicalType: table
            slaProperties:
              - property: latency
                element: orders
                value: 15
                unit: minutes
                customProperties:
                  - vendor: packata
                    property: evidence
                    value:
                      file: ./orders.sla.yaml
                      entry: delivery
            """);
        File.WriteAllText(Path.Combine(_root, "orders.sla.yaml"), """
            evidence:
              delivery:
                source:
                  window:
                    timestampField: delivered_at
                    lookback: '1.00:00:00'
                maxTimestampDifference:
                  startTimestampField: event_at
                  endTimestampField: delivered_at
            """);
        var args = new[] { "sla", "check", source, "--as-of", "2026-11-28T10:00:00Z", "--output-format", "json" };

        var result = Run(args);

        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        using var report = JsonDocument.Parse(result.Output);
        Assert.That(report.RootElement.GetProperty("results")[0].GetProperty("measuredValue").GetProperty("elapsed").GetString(),
            Is.EqualTo("00:07:00"));

        command.CommandText = "INSERT INTO orders VALUES ('2026-11-28T09:53:00Z', NULL, NULL)";
        command.ExecuteNonQuery();
        var incomplete = Run(args);
        Assert.That(incomplete.ExitCode, Is.EqualTo(4), incomplete.Output + incomplete.Error);
        Assert.That(incomplete.Output, Does.Contain("SLA_TIMESTAMP_MISSING_OR_INVALID"));
    }

    [Test]
    public async Task Quality_run_dispatches_sql_and_library_against_offline_sqlite_and_blocks_writes()
    {
        var pack = ConfigurePack(standalone: true);
        using var handler = new Downloads(pack.Bytes);
        using (var connectors = new CliConnectors(Configuration, new HttpClient(handler)))
            await connectors.InstallAsync(pack.Entry.Provider, CancellationToken.None);
        Configuration.Set("connectors.offline", "true");
        Seed();
        var source = Path.Combine(_root, "quality.odcs.yaml");
        File.WriteAllText(source, """
            apiVersion: v3.2.0
            kind: DataContract
            id: sql-quality
            version: 1.0.0
            status: active
            schema:
              - name: customers
                physicalName: customers
                quality:
                  - id: sql-count
                    type: sql
                    query: SELECT count(*) FROM {object}
                    mustBe: 1
                  - id: catalog-count
                    type: library
                    metric: rowCount
                    mustBe: 1
                  - id: attempted-write
                    type: sql
                    query: DELETE FROM {object} RETURNING id
                    mustBe: 42
                  - id: attempted-disable-query-only
                    type: sql
                    query: PRAGMA query_only=OFF; DELETE FROM {object} RETURNING id
                    mustBe: 42
            servers:
              - server: db
                type: custom
                endpointUrl: sqlite://./warehouse.db?Pooling=false
                format: database
                database: warehouse.db
                schema: main
            """);
        using var loaded = await ContractSource.LoadAsync(source, "odcs", CancellationToken.None);
        Assert.That(ContractValidation.Validate(loaded).Where(d => d.Severity == MappingSeverity.Error), Is.Empty);
        Assert.That(loaded.Map().IsSuccessful, Is.True);
        var result = Run("quality", "run", source);
        Assert.That(result.ExitCode, Is.EqualTo(2), result.Output + result.Error);
        Assert.That(result.Output, Is.Not.Empty, result.Error);
        var document = Newtonsoft.Json.Linq.JObject.Parse(result.Output);
        OorsReport.Validate(document);
        Assert.That(document["results"]!.Select(r => (string?)r["status"]), Is.EqualTo(new[] { "pass", "pass", "error", "error" }), result.Output);
        Assert.That(document["customProperties"]!.Single(p => (string?)p["property"] == "engines")["value"]!.Count(), Is.EqualTo(2));
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root, "warehouse.db") + ";Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM customers";
        Assert.That(command.ExecuteScalar(), Is.EqualTo(1L));
    }

    private string WriteContract()
    {
        var source = Path.Combine(_root, "datapackage.json");
        File.WriteAllText(source, """
            {
              "name": "warehouse",
              "resources": [{
                "name": "customers",
                "connection": "sqlite://./warehouse.db?Pooling=false",
                "dialect": { "table": "customers", "namespace": "main" }
              }]
            }
            """);
        return source;
    }

    private (int ExitCode, string Output, string Error) Run(params string[] arguments) => RunWithEnvironment([], arguments);

    private (int ExitCode, string Output, string Error) RunWithEnvironment(Dictionary<string, string> environment, params string[] arguments)
        => RunWithEnvironmentIn(environment, "", arguments);

    private (int ExitCode, string Output, string Error) RunInRoot(Dictionary<string, string> environment, params string[] arguments)
        => RunWithEnvironmentIn(environment, _root, arguments);

    private (int ExitCode, string Output, string Error) RunWithEnvironmentIn(Dictionary<string, string> environment,
        string directory, string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, WorkingDirectory = directory };
        start.Environment["PACKATA_CONFIG_HOME"] = _root;
        start.Environment.Remove("DUBURL_PROVIDER_STORE");
        foreach (var variable in environment) start.Environment[variable.Key] = variable.Value;
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

    private sealed class Downloads(byte[] bytes) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public bool Fail { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            if (Fail) throw new HttpRequestException("https://user:secret@catalog.test/private");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }
}
