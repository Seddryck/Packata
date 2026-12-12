using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class QualityScopeTests
{
    internal const string Contract = """
        apiVersion: v3.2.0
        kind: DataContract
        id: scoped-quality
        version: 1.0.0
        status: active
        schema:
          - name: orders
            physicalName: actual_orders
            quality:
              - id: batch-has-rows
                type: library
                metric: rowCount
                mustBeGreaterThan: 0
                customProperties:
                  - vendor: packata
                    property: scopes
                    value:
                      batch:
                        property: batch_id
                        operator: equals
                        parameters: {value: batchId}
                      window:
                        property: created_at
                        operator: timestampRange
                        parameters: {start: from, end: to}
              - id: all-orders
                type: library
                metric: rowCount
                mustBe: 3
            properties:
              - name: batch_id
                physicalName: batch_physical
                logicalType: string
              - name: created_at
                physicalName: created_physical
                logicalType: timestamp
        """;

    internal const string Csv = """

        servers:
          - server: local
            type: local
            path: orders.csv
            format: csv
        """;

    internal static string FileContract => Contract.Replace("physicalName: actual_orders", "physicalType: file", StringComparison.Ordinal)
        .Replace("        physicalName: batch_physical\n", "", StringComparison.Ordinal)
        .Replace("        physicalName: created_physical\n", "", StringComparison.Ordinal) + Csv;

    private const string Database = """

        servers:
          - server: warehouse
            type: custom
            endpointUrl: sqlite://./orders.db?Pooling=false
            format: database
            database: orders.db
            schema: main
        """;

    [TestCase(false, "batch")]
    [TestCase(false, "window")]
    [TestCase(true, "batch")]
    [TestCase(true, "window")]
    public async Task FiltersBeforeMeasuringThroughCsvAndSqlite(bool database, string scope)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", database ? Contract + Database : FileContract);
        if (database) await CreateDatabase(workspace);
        else WriteCsv(workspace);
        string[] selection = scope == "batch" ? ["--scope-param", "batchId=b"] :
            ["--scope-param", "from=2026-12-10T00:00:00Z", "--scope-param", "to=2026-12-11T00:00:00Z"];
        var result = await CliWorkspace.Run(["quality", "run", source, "--id", "batch-has-rows", "--scope", scope, ..selection]);
        Assert.That(result.ExitCode, Is.Zero, result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        OorsReport.Validate(report);
        Assert.That((long?)report["results"]![0]!["measure"]!["value"], Is.EqualTo(1));
        Assert.That((string?)Property(report, "scope")["name"], Is.EqualTo(scope));
        Assert.That((bool?)Property(report, "scope")["coverage"]!["complete"], Is.True);

        var full = await CliWorkspace.Run("quality", "run", source);
        Assert.That(full.ExitCode, Is.Zero, full.Error + full.Output);
        Assert.That((long?)JObject.Parse(full.Output)["results"]![0]!["measure"]!["value"], Is.EqualTo(3));
    }

    [Test]
    public async Task EmptyScopeMeasuresZeroAndInvalidBindingsNeverProduceAReport()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", FileContract);
        WriteCsv(workspace);
        var result = await CliWorkspace.Run("quality", "run", source, "--id", "batch-has-rows", "--scope", "batch", "--scope-param", "batchId=absent");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That((long?)report["results"]![0]!["measure"]!["value"], Is.Zero);
        Assert.That((bool?)Property(report, "scope")["coverage"]!["complete"], Is.True);

        string[][] invalid =
        [
            ["--scope", "batch", "--scope-param", "batchId=b"], // all-orders has no scopes
            ["--id", "batch-has-rows", "--scope", "batch"],
            ["--id", "batch-has-rows", "--scope", "batch", "--scope-param", "wrong=b"],
            ["--id", "batch-has-rows", "--scope", "batch", "--scope-param", "batchId=b", "--scope-param", "batchId=c"],
            ["--id", "batch-has-rows", "--scope", "window", "--scope-param", "from=2026-12-10T00:00:00", "--scope-param", "to=2026-12-11T00:00:00Z"]
        ];
        foreach (var selection in invalid)
        {
            var failure = await CliWorkspace.Run(["quality", "run", source, ..selection]);
            Assert.That(failure.ExitCode, Is.EqualTo(2), failure.Error);
            Assert.That(failure.Output, Is.Empty);
        }
    }

    [TestCase("property: batch_id", "property: absent")]
    [TestCase("operator: equals", "operator: unknown")]
    [TestCase("parameters: {value: batchId}", "parameters: {from: batchId}")]
    public async Task InvalidDeclarationsFailContractValidation(string original, string replacement)
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", Contract.Replace(original, replacement, StringComparison.Ordinal) + Csv);
        var result = await CliWorkspace.Run("quality", "run", source);
        Assert.That(result.ExitCode, Is.EqualTo(2));
        Assert.That(result.Error, Does.Contain("ODCS_QUALITY_SCOPE"));
        Assert.That(result.Output, Is.Empty);
    }

    [TestCase("SELECT count(*) FROM {object} AS selected", 0)]
    [TestCase("SELECT count(*) FROM actual_orders", 2)]
    public async Task ScopedSqlRequiresAnExplicitObjectBinding(string query, int exitCode)
    {
        using var workspace = new CliWorkspace();
        var sql = Contract.Replace("type: library\n        metric: rowCount",
            $"type: sql\n        query: {query}", StringComparison.Ordinal).Replace("mustBeGreaterThan: 0", "mustBe: 1", StringComparison.Ordinal);
        var source = workspace.Write("contract.yaml", sql + Database);
        await CreateDatabase(workspace);
        var result = await CliWorkspace.Run("quality", "run", source, "--id", "batch-has-rows", "--scope", "batch", "--scope-param", "batchId=b");
        Assert.That(result.ExitCode, Is.EqualTo(exitCode), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That((string?)report["results"]![0]!["status"], Is.EqualTo(exitCode == 0 ? "pass" : "error"));
    }

    internal static JToken Property(JToken container, string name) =>
        container["customProperties"]!.Single(property => (string?)property["property"] == name)["value"]!;

    internal static void WriteCsv(CliWorkspace workspace) => workspace.Write("orders.csv",
        "batch_id,created_at\r\na,2026-12-09T23:59:59\r\nb,2026-12-10T00:00:00\r\nc,2026-12-11T00:00:00\r\n");

    private static async Task CreateDatabase(CliWorkspace workspace)
    {
        _ = typeof(DubUrl.Provider.Sqlite.Discovery.SqliteMetadataReader).Assembly;
        var path = Path.Combine(workspace.Path, "orders.db");
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE actual_orders (batch_physical TEXT, created_physical TEXT);
            INSERT INTO actual_orders VALUES ('a', '2026-12-09T23:59:59Z'), ('b', '2026-12-10T00:00:00Z'), ('c', '2026-12-11T00:00:00Z');
            """;
        await command.ExecuteNonQueryAsync();
    }
}
