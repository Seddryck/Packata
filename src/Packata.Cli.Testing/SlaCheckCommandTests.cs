using System.Data;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Execution;
using Packata.Core.Reading;

namespace Packata.Cli.Testing;

public sealed class SlaCheckCommandTests
{
    private const string Contract = """
        apiVersion: v3.2.0
        kind: DataContract
        id: orders-contract
        version: 1.0.0
        status: active
        slaProperties:
          - property: freshness
            element: orders.loaded_at
            value: 2
            unit: hours
            customProperties:
              - vendor: packata
                property: evidence
                value:
                  file: ./orders.sla.yaml
                  entry: ordersFreshness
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

    private const string Evidence = """
        evidence:
          ordersFreshness:
            latestTimestampAge:
              timestampField: loaded_at
        """;

    private const string Reference = "2026-11-28T10:00:00Z";

    [Test]
    public async Task Observation_cancellation_reaches_the_deferred_endpoint_read()
    {
        var endpoint = new DataEndpoint("production", null, EndpointKind.Inline, null, new InlineLocation(null));
        var asset = new DataAsset("orders", "orders", null, null, AssetKind.Table, null, []);
        var contract = new DataContract(new("orders-contract"), new(), [asset], [endpoint], new());
        var binding = new SlaEvaluationBinding(new(SlaCommitmentKind.Freshness, 0), new("orders"),
            endpoint.Id, SlaEndpointObservations.SourceId, SlaMeasurementPolicy.AgeOfLatestTimestamp, "loaded_at");
        var asOf = DateTimeOffset.UnixEpoch;
        using var cancellation = new CancellationTokenSource();
        var readerFactory = new Mock<IDataEndpointReaderFactory>(MockBehavior.Strict);
        readerFactory.Setup(factory => factory.OpenAsync(It.IsAny<DataEndpointReadRequest>(), cancellation.Token))
            .Returns(() => ValueTask.FromCanceled<IDataReader>(cancellation.Token));
        var observations = new SlaEndpointObservations(contract, readerFactory.Object, maxRows: 10);
        var snapshot = await observations.ObserveAsync(new(binding, "snapshot", asOf, new(DateTimeOffset.MinValue, asOf)),
            cancellation.Token);

        Assert.That(snapshot, Is.Not.Null);
        cancellation.Cancel();
        await using var rows = snapshot.Rows.GetAsyncEnumerator();
        Assert.That(async () => await rows.MoveNextAsync(), Throws.InstanceOf<OperationCanceledException>());
        readerFactory.Verify(factory => factory.OpenAsync(It.IsAny<DataEndpointReadRequest>(), cancellation.Token), Times.Once);
    }

    [TestCase("08:00", 0, "pass", "02:00:00")]
    [TestCase("07:30", 1, "violation", "02:30:00")]
    public async Task Reports_age_of_latest_load_against_inclusive_limit(string latest, int exit, string outcome, string age)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("orders.csv", $"loaded_at\r\n2026-11-28T{latest}:00Z\r\n2026-11-27T01:00:00Z\r\n2026-11-28T07:00:00Z\r\n");
        var result = await Run(workspace);
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Error + result.Output);
        var report = JObject.Parse(result.Output);
        var check = report["results"]!.Single();
        Assert.Multiple(() =>
        {
            Assert.That((string?)report["outcome"], Is.EqualTo(outcome));
            Assert.That((string?)check["outcome"], Is.EqualTo(outcome));
            Assert.That((string?)check["endpoint"], Is.EqualTo("production"));
            Assert.That((DateTimeOffset?)check["observationTime"], Is.EqualTo(DateTimeOffset.Parse(Reference)));
            Assert.That((string?)check["commitmentId"], Is.EqualTo("sla:orders-contract:/sla/freshness/0"));
            Assert.That((string?)check["policy"], Is.EqualTo("latestTimestampAge"));
            Assert.That((string?)check["measuredValue"]!["elapsed"], Is.EqualTo(age));
            Assert.That((string?)check["unit"], Is.EqualTo("elapsed duration"));
            Assert.That((string?)check["threshold"]!["operator"], Is.EqualTo("LessOrEqual"));
            Assert.That((string?)check["threshold"]!["value"]!["elapsed"], Is.EqualTo("02:00:00"));
        });
    }

    [TestCase(false, false, "hours", "02:00:00")]
    [TestCase(true, false, "hours", null)]
    [TestCase(true, true, "hours", "02:00:00")]
    [TestCase(true, false, "wk", "14.00:00:00")]
    public async Task ConfiguredUnitsControlWhichDurationsAreEvaluated(bool profile, bool legacy, string token, string? expected)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("config.json", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["mapping.odcs.enableUcumUnits"] = profile.ToString(),
            ["mapping.odcs.allowLegacySlaUnits"] = legacy.ToString()
        }));
        workspace.Write("orders.csv", "loaded_at\r\n2026-11-28T08:00:00Z\r\n");
        workspace.Write("orders.sla.yaml", Evidence);
        var source = workspace.Write("orders.odcs.yaml", Contract.Replace("unit: hours", "unit: " + token));
        var result = await CliWorkspace.RunWithEnvironment(new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path },
            "sla", "check", source, "--endpoint", "production", "--output-format", "json", "--as-of", Reference);
        Assert.That(result.ExitCode, Is.EqualTo(expected is null ? 1 : 0), result.Output + result.Error);
        if (expected is null)
        {
            Assert.That(result.Error, Does.Contain("ODCS_SLA_UNIT").And.Contain("'h'"));
            Assert.That(result.Output, Is.Empty);
            return;
        }
        var report = JObject.Parse(result.Output);
        Assert.That((string?)report["results"]!.Single()["threshold"]!["value"]!["elapsed"], Is.EqualTo(expected));
    }

    [TestCase("250", "ms", "09:59:59.750", 0)]
    [TestCase("0.25", "s", "09:59:59.750", 0)]
    [TestCase("250", "ms", "09:59:59.749", 1)]
    public async Task SubsecondThresholdsAreInclusive(string value, string unit, string time, int exit)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("config.json", """{"mapping.odcs.enableUcumUnits":"true"}""");
        workspace.Write("orders.csv", $"loaded_at\r\n2026-11-28T{time}Z\r\n");
        workspace.Write("orders.sla.yaml", Evidence);
        var source = workspace.Write("orders.odcs.yaml", Contract.Replace("value: 2", $"value: {value}")
            .Replace("unit: hours", $"unit: {unit}"));
        var result = await CliWorkspace.RunWithEnvironment(new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path },
            "sla", "check", source, "--endpoint", "production", "--output-format", "json", "--as-of", Reference);
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Output + result.Error);
        var report = JObject.Parse(result.Output);
        Assert.That((string?)report["results"]!.Single()["threshold"]!["value"]!["elapsed"], Is.EqualTo("00:00:00.2500000"));
    }

    [TestCase("missing", "MISSING_SLA_EVIDENCE")]
    [TestCase("ambiguous", "INVALID_SLA_EVIDENCE_REFERENCE")]
    [TestCase("unsupported", "UNSUPPORTED_SLA_COMMITMENT")]
    public async Task Reports_compilation_findings_as_incomplete(string scenario, string code)
    {
        using var workspace = new CliWorkspace();
        var document = scenario switch
        {
            "missing" => Contract.Replace("vendor: packata", "vendor: example"),
            "unsupported" => Contract.Replace("property: freshness", "property: retention"),
            _ => Contract.Replace("servers:", """
                      - vendor: packata
                        property: evidence
                        value:
                          file: ./orders.sla.yaml
                          entry: ordersFreshness
                servers:
                """)
        };
        var result = await Run(workspace, document);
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
        var result = await Run(workspace);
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
        var result = await Run(workspace, Contract.Replace("servers:", retention + "\nservers:"));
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
        Assert.That(result.Output, Does.Contain("--endpoint").And.Contain("--as-of")
            .And.Contain("--output-format").And.Contain("4 incomplete"));
        Assert.That(result.Output, Does.Not.Contain("--bindings"));
    }

    [Test]
    public async Task Evidence_file_cannot_be_supplied_as_a_command_line_option()
    {
        var result = await CliWorkspace.Run("sla", "check", "orders.odcs.yaml", "--bindings", "orders.sla.yaml");
        Assert.That(result.ExitCode, Is.EqualTo(2), result.Error + result.Output);
    }

    [Test]
    public async Task Text_reports_the_measured_age()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("orders.csv", "loaded_at\r\n2026-11-28T07:30:00Z\r\n");
        var result = await Run(workspace, format: "text");
        Assert.That(result.ExitCode, Is.EqualTo(1), result.Error + result.Output);
        Assert.That(result.Output, Does.Contain("violation").And.Contain("02:30:00").And.Contain("02:00:00"));
    }

    [Test]
    public async Task Omitted_as_of_uses_the_current_utc_time()
    {
        using var workspace = new CliWorkspace();
        var before = DateTimeOffset.UtcNow;
        workspace.Write("orders.csv", $"loaded_at\r\n{before.AddMinutes(-5):O}\r\n");
        var result = await Run(workspace, asOf: null);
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
        var result = await Run(workspace);
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Error + result.Output);
        var check = JObject.Parse(result.Output)["results"]!.Single();
        Assert.That((string?)check["diagnostics"]!.Single()["code"], Is.EqualTo("ROW_BUDGET"));
    }

    private static Task<CliResult> Run(CliWorkspace workspace, string document = Contract, string format = "json", string? asOf = Reference)
    {
        workspace.Write("orders.sla.yaml", Evidence);
        var source = workspace.Write("orders.odcs.yaml", document);
        string[] observationTime = asOf is null ? [] : ["--as-of", asOf];
        return workspace.RunInWorkspace(["sla", "check", source, "--endpoint", "production", "--output-format", format, .. observationTime]);
    }
}
