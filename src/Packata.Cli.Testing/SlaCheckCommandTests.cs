using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class SlaCheckCommandTests
{
    private const string Contract = """
        apiVersion: v3.2.0
        kind: DataContract
        id: orders-contract
        version: 1.0.0
        status: active
        slaDefaultElement: orders.loaded_at
        slaProperties:
          - property: freshness
            value: 2
            unit: hours
        servers:
          - server: staging
            type: local
            path: staging.csv
            format: csv
          - server: production
            type: local
            path: orders.csv
            format: csv
        schema:
          - name: orders
            properties:
              - name: loaded_at
                logicalType: timestamp
        """;

    private const string Binding = """
          - commitment:
              kind: Freshness
              index: 0
            target:
              assetId: orders
              fieldPath: [loaded_at]
            endpointId: production
            sourceId: endpoint
            policy: AgeOfLatestTimestamp
            timestampField: loaded_at
            lookback: '1.00:00:00'
        """;

    private const string Header = "slaId: orders-sla\nbindings:\n";
    private const string Reference = "2026-11-28T10:00:00Z";

    [TestCase("08:00", 0, "pass", "02:00:00")]
    [TestCase("07:30", 1, "violation", "02:30:00")]
    public async Task Reports_age_of_latest_load_against_inclusive_limit(string latest, int exit, string outcome, string age)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("orders.csv", $"loaded_at\r\n2026-11-28T{latest}:00Z\r\n2026-11-27T01:00:00Z\r\n2026-11-28T07:00:00Z\r\n");
        var result = await Run(workspace, Header + Binding + "\n" + Binding.Replace("production", "staging"));
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        var check = report["results"]!.Single();
        Assert.Multiple(() =>
        {
            Assert.That((string?)report["outcome"], Is.EqualTo(outcome));
            Assert.That((string?)check["outcome"], Is.EqualTo(outcome));
            Assert.That((string?)check["endpoint"], Is.EqualTo("production"));
            Assert.That((DateTimeOffset?)check["observationTime"], Is.EqualTo(DateTimeOffset.Parse(Reference)));
            Assert.That((string?)check["commitmentId"], Is.EqualTo("sla:orders-sla:/sla/freshness/0"));
            Assert.That((string?)check["policy"], Is.EqualTo("AgeOfLatestTimestamp"));
            Assert.That((string?)check["measuredValue"]!["elapsed"], Is.EqualTo(age));
            Assert.That((string?)check["unit"], Is.EqualTo("elapsed duration"));
            Assert.That((string?)check["threshold"]!["operator"], Is.EqualTo("LessOrEqual"));
            Assert.That((string?)check["threshold"]!["value"]!["elapsed"], Is.EqualTo("02:00:00"));
        });
    }

    [TestCase("missing", "MISSING_SLA_BINDING")]
    [TestCase("ambiguous", "AMBIGUOUS_SLA_BINDING")]
    [TestCase("unsupported", "UNSUPPORTED_SLA_COMMITMENT")]
    public async Task Reports_compilation_findings_as_incomplete(string scenario, string code)
    {
        using var workspace = new CliWorkspace();
        var document = scenario == "unsupported" ? Contract.Replace("property: freshness", "property: retention") : Contract;
        var bindings = scenario switch
        {
            "missing" or "unsupported" => "slaId: orders-sla\nbindings: []",
            _ => Header + Binding + "\n" + Binding
        };
        var result = await Run(workspace, bindings, document);
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That((string?)report["outcome"], Is.EqualTo("incomplete"));
        var finding = report["findings"]!.Single();
        Assert.That((string?)finding["code"], Is.EqualTo(code));
        Assert.That((string?)finding["threshold"]!["value"]!["elapsed"], Is.EqualTo("02:00:00"));
    }

    [TestCase(null, "SLA_OBSERVATION_READ_FAILED")]
    [TestCase("other\r\n01\r\n", "SLA_TIMESTAMP_COLUMN_UNAVAILABLE")]
    [TestCase("loaded_at\r\n2026-11-28T08:00:00Z\r\ninvalid\r\n", "SLA_TIMESTAMP_MISSING_OR_INVALID")]
    [TestCase("loaded_at\r\n2026-11-28T10:01:00Z\r\n", "SLA_OUT_OF_WINDOW_TIMESTAMP")]
    public async Task Requires_complete_observations(string? csv, string code)
    {
        using var workspace = new CliWorkspace();
        if (csv is not null) workspace.Write("orders.csv", csv);
        var result = await Run(workspace, Header + Binding);
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        var check = report["results"]!.Single();
        Assert.That((string?)check["outcome"], Is.EqualTo("incomplete"));
        Assert.That((string?)check["diagnostics"]!.Single()["code"], Is.EqualTo(code));
        Assert.That(check["measuredValue"]!.Type, Is.EqualTo(JTokenType.Null));
    }

    [Test]
    public async Task Incomplete_takes_precedence_over_a_known_violation()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("orders.csv", "loaded_at\r\n2026-11-28T07:30:00Z\r\n");
        var retention = "\n  - property: retention\n    value: 30\n    unit: days";
        var result = await Run(workspace, Header + Binding, Contract.Replace("servers:", retention + "\nservers:"));
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        Assert.That((string?)report["outcome"], Is.EqualTo("incomplete"));
        Assert.That((string?)report["results"]!.Single()["outcome"], Is.EqualTo("violation"));
        Assert.That((string?)report["findings"]!.Single()["code"], Is.EqualTo("UNSUPPORTED_SLA_COMMITMENT"));
    }

    [Test]
    public async Task Help_lists_options_and_exit_codes()
    {
        var result = await CliWorkspace.Run("sla", "check", "--help");
        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(result.Output, Does.Contain("--endpoint").And.Contain("--bindings").And.Contain("--as-of")
            .And.Contain("--output-format").And.Contain("4 incomplete"));
    }

    [Test]
    public async Task Text_reports_the_measured_age()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("orders.csv", "loaded_at\r\n2026-11-28T07:30:00Z\r\n");
        var result = await Run(workspace, Header + Binding, format: "text");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        Assert.That(result.Output, Does.Contain("violation").And.Contain("02:30:00").And.Contain("02:00:00"));
    }

    [Test]
    public async Task Omitted_as_of_uses_the_current_utc_time()
    {
        using var workspace = new CliWorkspace();
        var before = DateTimeOffset.UtcNow;
        workspace.Write("orders.csv", $"loaded_at\r\n{before.AddMinutes(-5):O}\r\n");
        var result = await workspace.RunInWorkspace("sla", "check", workspace.Write("orders.odcs.yaml", Contract),
            "--endpoint", "production", "--bindings", workspace.Write("production.sla.yaml", Header + Binding), "--output-format", "json");
        var after = DateTimeOffset.UtcNow;

        Assert.That(result.ExitCode, Is.Zero, result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        var observationTime = (DateTimeOffset)report["observationTime"]!;
        Assert.That(observationTime, Is.InRange(before, after));
        Assert.That((DateTimeOffset)report["results"]!.Single()["observationTime"]!, Is.EqualTo(observationTime));
    }

    [Test]
    public async Task Exceeding_the_scan_budget_is_incomplete_even_with_a_passing_timestamp()
    {
        using var workspace = new CliWorkspace();
        var older = string.Concat(Enumerable.Repeat("2026-11-27T01:00:00Z\r\n", 100_000));
        workspace.Write("orders.csv", "loaded_at\r\n2026-11-28T08:00:00Z\r\n" + older);
        var result = await Run(workspace, Header + Binding);
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Error + result.Output);
        var check = JObject.Parse(result.Output)["results"]!.Single();
        Assert.That((string?)check["diagnostics"]!.Single()["code"], Is.EqualTo("ROW_BUDGET"));
    }

    private static Task<CliResult> Run(CliWorkspace workspace, string bindings, string document = Contract, string format = "json")
        => workspace.RunInWorkspace("sla", "check", workspace.Write("orders.odcs.yaml", document), "--endpoint", "production",
            "--bindings", workspace.Write("production.sla.yaml", bindings), "--as-of", Reference, "--output-format", format);
}
