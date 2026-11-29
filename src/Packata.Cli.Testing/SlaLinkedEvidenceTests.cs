using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class SlaLinkedEvidenceTests
{
    private const string Contract = """
        apiVersion: v3.2.0
        kind: DataContract
        id: orders-contract
        version: '1.0.0'
        status: active
        servers:
          - server: production
            type: local
            path: orders.csv
            format: csv
        schema:
          - name: orders
            properties:
              - name: loaded_at
                logicalType: timestamp
              - name: event_at
                logicalType: timestamp
              - name: delivered_at
                logicalType: timestamp
        slaProperties:
          - id: freshness
            property: freshness
            element: orders.loaded_at
            value: 2
            unit: hours
            customProperties:
              - vendor: packata
                property: evidence
                value:
                  file: ./evidence/orders.sla.yaml
                  entry: ordersFreshness
          - id: latency
            property: latency
            element: orders
            value: 15
            unit: minutes
            customProperties:
              - vendor: packata
                property: evidence
                value:
                  file: ./evidence/orders.sla.yaml
                  entry: ordersDeliveryLatency
        """;

    private const string Evidence = """
        evidence:
          ordersFreshness:
            latestTimestampAge:
              timestampField: loaded_at
          ordersDeliveryLatency:
            source:
              window:
                timestampField: delivered_at
                lookback: '1.00:00:00'
            maxTimestampDifference:
              startTimestampField: event_at
              endTimestampField: delivered_at
        """;

    [TestCase("2026-11-28T07:30:00Z", "2026-11-28T07:15:00Z", "2026-11-28T07:25:00Z", "violation", "pass", 1)]
    [TestCase("2026-11-28T09:45:00Z", "2026-11-27T09:50:00Z", "2026-11-27T10:10:00Z", "pass", "violation", 1)]
    [TestCase("2026-11-28T08:00:00Z", "2026-11-28T07:40:00Z", "2026-11-28T07:55:00Z", "pass", "pass", 0)]
    public async Task Applies_both_policies_to_the_inherited_asset(string load, string start, string end,
        string freshness, string latency, int exit)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("orders.csv", $"loaded_at,event_at,delivered_at\r\n{load},{start},{end}\r\n"
            + "2026-11-27T01:00:00Z,2026-11-26T01:00:00Z,2026-11-27T01:00:00Z\r\n"
            + "2026-11-27T01:00:00Z,unreadable,2026-11-28T10:00:00Z\r\n"
            + "2026-11-27T01:00:00Z,unreadable,2026-11-28T10:01:00Z\r\n");
        var result = await Run(workspace);
        Assert.That(result.ExitCode, Is.EqualTo(exit), result.Output + result.Error);
        var report = JObject.Parse(result.Output);
        Assert.Multiple(() =>
        {
            Assert.That((string?)report["endpoint"], Is.EqualTo("production"));
            Assert.That((string?)Check(report, "/freshness/0")["outcome"], Is.EqualTo(freshness));
            Assert.That((string?)Check(report, "/latency/0")["outcome"], Is.EqualTo(latency));
            Assert.That((string?)Check(report, "/freshness/0")["policy"], Is.EqualTo("latestTimestampAge"));
            Assert.That((string?)Check(report, "/latency/0")["policy"], Is.EqualTo("maxTimestampDifference"));
        });
    }

    [Test]
    public async Task An_older_load_can_violate_freshness_when_no_deliveries_are_in_the_window()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("orders.csv", "loaded_at,event_at,delivered_at\r\n2026-11-27T07:30:00Z,2026-11-27T07:15:00Z,2026-11-27T07:25:00Z\r\n");
        var result = await Run(workspace);
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Output + result.Error);
        var report = JObject.Parse(result.Output);
        Assert.That((string?)Check(report, "/freshness/0")["outcome"], Is.EqualTo("violation"));
        Assert.That((string?)Check(report, "/latency/0")["outcome"], Is.EqualTo("incomplete"));
    }

    [TestCase("entry: missing", "SLA_EVIDENCE_UNAVAILABLE")]
    [TestCase("entry: ''", "INVALID_SLA_EVIDENCE_REFERENCE")]
    public async Task Invalid_evidence_links_have_commitment_findings(string entry, string code)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("orders.csv", "loaded_at,event_at,delivered_at\r\n2026-11-28T09:00:00Z,2026-11-28T07:15:00Z,2026-11-28T07:25:00Z\r\n");
        var result = await Run(workspace, Contract.Replace("entry: ordersFreshness", entry));
        Assert.That(result.ExitCode, Is.EqualTo(4), result.Output + result.Error);
        var finding = JObject.Parse(result.Output)["findings"]!.Single();
        Assert.That((string?)finding["code"], Is.EqualTo(code));
        Assert.That((string?)finding["commitmentId"], Does.EndWith("/freshness/0"));
    }

    private static Task<CliResult> Run(CliWorkspace workspace, string contract = Contract)
    {
        workspace.Write("evidence/orders.sla.yaml", Evidence);
        return CliWorkspace.Run("sla", "check", workspace.Write("orders.odcs.yaml", contract),
            "--as-of", "2026-11-28T10:00:00Z", "--output-format", "json");
    }

    private static JToken Check(JObject report, string suffix)
        => report["results"]!.Single(check => ((string)check["commitmentId"]!).EndsWith(suffix, StringComparison.Ordinal));
}
