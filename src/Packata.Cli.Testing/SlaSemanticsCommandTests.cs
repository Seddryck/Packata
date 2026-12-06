using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class SlaSemanticsCommandTests
{
    private const string Reference = "2026-12-06T08:00:00Z";
    private const string Contract = """
        apiVersion: v3.2.0
        kind: DataContract
        id: orders-contract
        version: 1.0.0
        status: active
        servers:
          - server: production
            type: local
            path: orders.csv
            format: csv
        schema:
          - name: orders
            properties:
              - name: order_ts
                logicalType: timestamp
              - name: loaded_at
                logicalType: timestamp
              - name: order_date
                logicalType: date
        """;

    [TestCase("2026-12-06T06:00:00Z,a", "pass", 0)]
    [TestCase("2026-12-06T05:59:00Z,a", "violation", 1)]
    [TestCase("2026-12-06T04:00:00Z,a\n,b\n2026-12-06T08:30:00+01:00,c", "pass", 0)]
    [TestCase("2026-12-06T06:00:00,a", "pass", 0)]
    [TestCase("2026-12-06T08:01:00Z,a", "pass", 0)]
    [TestCase("", "violation", 1)]
    [TestCase(",a\n,b", "violation", 1)]
    [TestCase("2026-12-06T07:30:00Z,a\nmalformed,b", "incomplete", 4)]
    public async Task FreshnessMeasuresTheLatestTimestamp(string rows, string outcome, int exit)
    {
        using var workspace = new CliWorkspace();
        WriteCsv(workspace, "orders.csv", "order_ts,id\n" + (rows.Length == 0 ? "" : rows + "\n"));
        var path = workspace.Write("orders.odcs.yaml", Contract + "\nslaProperties:\n"
            + "  - {property: fr, element: orders.order_ts, value: 2, unit: h}");
        var result = await Check(workspace, path);
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Output + result.Error);
        var report = JObject.Parse(result.Output);
        Assert.That(CheckResult(report).Value<string>("outcome"), Is.EqualTo(outcome));
        Assert.That(CheckResult(report).Value<string>("policy"), Is.EqualTo("latestTimestampAge"));
    }

    [Test]
    public async Task DatesUseWholeDaysAndScheduledTime()
    {
        using var workspace = new CliWorkspace();
        WriteCsv(workspace, "orders.csv", "order_date\n2026-12-05\n");
        var path = workspace.Write("orders.odcs.yaml", Contract + "\nslaProperties:\n"
            + "  - {property: freshness, element: orders.order_date, value: 1, unit: d, scheduler: cron, schedule: '0 8 * * *'}");
        var config = Configure(workspace);
        var result = await CliWorkspace.RunWithEnvironment(config, "sla", "check", path,
            "--as-of", "2026-12-07T08:15:00Z", "--scheduled-at", Reference, "--output-format", "text");
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        Assert.That(result.Output, Does.Contain("Evaluation time: 2026-12-06T08:00:00").And.Contain("Measured: 1.00:00:00"));
        var unscheduled = await CliWorkspace.RunWithEnvironment(config, "sla", "check", path, "--as-of", "2026-12-07T08:15:00Z");
        Assert.That(unscheduled.ExitCode, Is.EqualTo(1), unscheduled.Output + unscheduled.Error);
    }

    [Test]
    public async Task OffsetlessTimestampsUseTheFieldDefaultTimezone()
    {
        using var workspace = new CliWorkspace();
        WriteCsv(workspace, "orders.csv", "order_ts\n2026-12-06T06:00:00\n");
        var path = workspace.Write("orders.odcs.yaml", Contract.Replace("- name: order_ts\n        logicalType: timestamp",
            "- name: order_ts\n        logicalType: timestamp\n        logicalTypeOptions: {defaultTimezone: Europe/Brussels}")
            + "\nslaProperties:\n  - {property: freshness, element: orders.order_ts, value: 2, unit: h}");
        var result = await Check(workspace, path);
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Output + result.Error);
        Assert.That(CheckResult(JObject.Parse(result.Output))["measuredValue"]!.Value<string>("elapsed"), Is.EqualTo("03:00:00"));
    }

    [TestCase(false, "06:30:00Z", "pass", 0, null)]
    [TestCase(true, "06:30:00Z", "pass", 0, null)]
    [TestCase(false, "06:31:00Z", "violation", 1, null)]
    [TestCase(true, "06:31:00Z", "violation", 1, null)]
    [TestCase(false, "05:59:59Z", "incomplete", 4, "SLA_INVALID_PAIR")]
    [TestCase(true, null, "incomplete", 4, "SLA_TIMESTAMP_MISSING_OR_INVALID")]
    public async Task BothLatencyFormsApplyTheMaximumPairedDelay(bool explicitElement, string? delivery,
        string outcome, int exit, string? diagnostic)
    {
        using var workspace = new CliWorkspace();
        var lastDelivery = delivery is null ? "" : $"2026-12-06T{delivery}";
        WriteCsv(workspace, "orders.csv", "order_ts,loaded_at\n2026-12-06T06:00:00Z,2026-12-06T06:20:00Z\n"
            + $"2026-12-06T06:00:00Z,{lastDelivery}\n");
        var path = workspace.Write("orders.odcs.yaml", Contract + Latency(explicitElement));
        var result = await Check(workspace, path, units: true);
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Output + result.Error);
        var check = CheckResult(JObject.Parse(result.Output));
        Assert.That(check.Value<string>("outcome"), Is.EqualTo(outcome));
        Assert.That(check.Value<string>("policy"), Is.EqualTo("maxTimestampDifference"));
        if (diagnostic is not null)
            Assert.That(check["diagnostics"]!.Single().Value<string>("code"), Is.EqualTo(diagnostic));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ValidationDoesNotOpenEndpointData(bool explicitElement)
    {
        using var workspace = new CliWorkspace();
        var path = workspace.Write("orders.odcs.yaml", Contract + Latency(explicitElement));
        var environment = new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path };
        var config = await CliWorkspace.RunWithEnvironment(environment, "config", "set", "mapping.odcs.enableSlaSemanticsRfc0071", "true");
        Assert.That(config.ExitCode, Is.Zero, config.Output + config.Error);
        var valid = await CliWorkspace.RunWithEnvironment(environment, "contract", "validate", path, "--output-format", "json");
        Assert.That(valid.ExitCode, Is.Zero, valid.Output + valid.Error);
        Assert.That(JObject.Parse(valid.Output).Value<bool>("officialSchemaValid"), Is.EqualTo(!explicitElement));
        var check = await Check(workspace, path);
        Assert.That(check.ExitCode, Is.EqualTo(4), check.Output + check.Error);
        Assert.That(CheckResult(JObject.Parse(check.Output))["diagnostics"]!.Single().Value<string>("code"),
            Is.EqualTo("SLA_OBSERVATION_READ_FAILED"));
    }

    [TestCase(true, "SLA_DELIVERY_EVIDENCE_MISSING")]
    [TestCase(false, "MISSING_SLA_EVIDENCE")]
    public async Task SingleTimestampLatencyRemainsIncompleteWithoutDeliveryEvidence(bool enabled, string code)
    {
        using var workspace = new CliWorkspace();
        var path = workspace.Write("orders.odcs.yaml", Contract + "\nslaProperties:\n"
            + "  - {property: latency, element: orders.order_ts, value: 30, unit: min}");
        var result = await Check(workspace, path, enabled: enabled);
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Output + result.Error);
        Assert.That(JObject.Parse(result.Output)["findings"]!.Single().Value<string>("code"), Is.EqualTo(code));
    }

    [TestCase(false, 0)]
    [TestCase(true, 4)]
    public async Task ExplicitEvidenceUsesItsWindowAndMustMatchBothDeclaredFields(bool incompatible, int exit)
    {
        using var workspace = new CliWorkspace();
        WriteCsv(workspace, "staging.csv", "order_ts,loaded_at\n2026-12-06T06:00:00Z,2026-12-06T07:00:00Z\n"
            + "2026-12-06T07:35:00Z,2026-12-06T07:55:00Z\n");
        workspace.Write("observations.yaml", $$"""
            evidence:
              deliveries:
                source:
                  window:
                    timestampField: loaded_at
                    lookback: '00:20:00'
                maxTimestampDifference:
                  startTimestampField: {{(incompatible ? "other_field" : "order_ts")}}
                  endTimestampField: loaded_at
            """);
        var native = Contract.Replace("schema:", """
              - server: staging
                type: local
                path: staging.csv
                format: csv
            schema:
            """);
        var path = workspace.Write("orders.odcs.yaml", native + Latency(explicitElement: true) + """

                customProperties:
                  - vendor: packata
                    property: evidence
                    value: {file: observations.yaml, entry: deliveries}
            """);
        var result = await Check(workspace, path, endpoint: "staging");
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Output + result.Error);
        var report = JObject.Parse(result.Output);
        Assert.That(report.Value<string>("endpoint"), Is.EqualTo("staging"));
        if (incompatible)
            Assert.That(report["findings"]!.Single().Value<string>("code"), Is.EqualTo("SLA_EVIDENCE_FIELD_MISMATCH"));
        else
            Assert.That(CheckResult(report).Value<string>("outcome"), Is.EqualTo("pass"));
    }

    private static string Latency(bool explicitElement) => "\nslaProperties:\n"
        + "  - property: latency\n    value: 30\n    unit: min\n"
        + (explicitElement ? "    element: orders.order_ts\n    availabilityElement: orders.loaded_at"
            : "    element: orders.order_ts,  orders.loaded_at");

    private static Task<CliResult> Check(CliWorkspace workspace, string path, bool units = false, bool enabled = true, string endpoint = "production")
        => CliWorkspace.RunWithEnvironment(Configure(workspace, enabled, units), "sla", "check", path,
            "--endpoint", endpoint, "--as-of", Reference, "--output-format", "json");

    private static IReadOnlyDictionary<string, string?> Configure(CliWorkspace workspace, bool enabled = true, bool units = false)
    {
        workspace.Write("config.json", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["mapping.odcs.enableSlaSemanticsRfc0071"] = enabled.ToString(),
            ["mapping.odcs.enableUcumUnits"] = units.ToString()
        }));
        return new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path };
    }

    private static void WriteCsv(CliWorkspace workspace, string name, string content)
        => workspace.Write(name, content.Replace("\n", "\r\n"));

    private static JToken CheckResult(JObject report) => report["results"]!.Single();
}
