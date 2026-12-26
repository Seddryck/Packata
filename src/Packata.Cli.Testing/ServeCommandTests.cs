using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using NUnit.Framework;
using Packata.Http;

namespace Packata.Cli.Testing;

public class ServeCommandTests
{
    [TestCase("--help")]
    [TestCase("--port", "-1")]
    [TestCase("--address", "invalid")]
    [TestCase("--formats", "invalid")]
    [TestCase("--batch-size", "0")]
    public async Task ServeSettingsExplainAndRejectInvalidInvocation(params string[] options)
    {
        var arguments = new[] { "data", "serve", "missing.json", "--asset", "customers", "--binding", "0" }.Concat(options).ToArray();
        var result = await CliWorkspace.Run(arguments);
        if (options[0] == "--help") Assert.That(result.Output, Does.Contain("--binding").And.Contain("--formats").And.Contain("--port"));
        else Assert.That(result.ExitCode, Is.EqualTo(2));
    }

    [Test]
    public async Task ServeRequiresExplicitAssetsAndBinding()
    {
        Assert.That((await CliWorkspace.Run("data", "serve", "missing.json")).ExitCode, Is.EqualTo(2));
        Assert.That((await CliWorkspace.Run("data", "serve", "missing.json", "--asset", "customers")).ExitCode, Is.EqualTo(2));
    }

    [Test]
    public async Task SelectionFailureProducesNoReadiness()
    {
        using var workspace = new CliWorkspace();
        var path = workspace.Write("contract.json", """
            {"name":"sample","resources":[{"name":"customers","path":"missing.csv","schema":{"fields":[{"name":"id","type":"integer"}]}}]}
            """);
        var result = await CliWorkspace.Run("data", "serve", path, "--asset", "missing", "--binding", "0");
        Assert.That(result.ExitCode, Is.EqualTo(2));
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.Contain("CLI140"));
    }

    [Test]
    public async Task CsvServiceEmitsMachineReadableReadinessAndNegotiatesSameAsset()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("customers.csv", "id,name\n1,Alice\n2,Bob\n");
        var path = workspace.Write("contract.json", """
            {"name":"sample","resources":[{"name":"customers","path":"customers.csv","format":"csv","schema":{"fields":[{"name":"id","type":"integer"},{"name":"name","type":"string"}]}}]}
            """);
        await WithServedAsset(path, "customers", async (http, asset) =>
        {
            foreach (var media in new[] { "application/x-ndjson", "application/avro", "application/vnd.apache.arrow.stream" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, asset.GetProperty("dataUrl").GetString());
                request.Headers.Accept.ParseAdd(media);
                using var response = await http.SendAsync(request);
                Assert.That((int)response.StatusCode, Is.EqualTo(200), await response.Content.ReadAsStringAsync());
                Assert.That(response.Content.Headers.ContentType!.MediaType, Is.EqualTo(media));
                Assert.That((await http.GetFromJsonAsync<TransferStatus>(response.Headers.GetValues("Packata-Completion").Single()))!.State,
                    Is.EqualTo("complete"));
            }
        });
    }

    [Test]
    public async Task PublishesSelectedAssetAtDeclaredUrlAndFormat()
    {
        using var workspace = new CliWorkspace();
        workspace.Write("readings.csv", "id\r\n1\r\n");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var url = $"http://127.0.0.1:{port}/temperature-points";
        var path = WritePublication(workspace, url, "ndjson");

        await WithServedAsset(path, "readings", async (http, asset) =>
        {
            Assert.That(http.BaseAddress!.Port, Is.EqualTo(port));
            Assert.That(asset.GetProperty("dataUrl").GetString(), Is.EqualTo("/temperature-points"));
            Assert.That(await ReadNdjson(http, url), Is.EqualTo(new[] { """{"id":"1"}""" }));
            using var discovery = await http.GetFromJsonAsync<JsonDocument>("/assets");
            Assert.That(discovery!.RootElement.EnumerateArray().Select(entry => entry.GetProperty("assetId").GetString()),
                Is.EqualTo(new[] { "readings" }));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/avro");
            using var response = await http.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotAcceptable));
        }, "--publish-server", "temperature_api");
    }

    [TestCase("ndjson")]
    [TestCase("arrow")]
    public async Task PublishesProjectionFromAnExternalOdcsContract(string format)
    {
        using var workspace = new CliWorkspace();
        workspace.Write("source/readings.csv", "id\r\n1\r\n");
        workspace.Write("source/contract.yaml", """
            apiVersion: v3.2.0
            kind: DataContract
            id: sensor-timeseries
            version: '1.0.0'
            status: draft
            servers:
              - {server: readings_csv, type: local, path: readings.csv, format: csv}
            schema:
              - id: sensor_readings
                name: readings
                properties: [{name: id, logicalType: integer}]
            """);
        var path = workspace.Write("publication.odcs.yaml", """
            apiVersion: v3.2.0
            kind: DataContract
            id: temperature-points
            version: '1.0.0'
            status: draft
            servers:
              - server: temperature_api
                type: api
                location: http://localhost:58012/points
                customProperties:
                  - {vendor: packata, property: format, value: ndjson}
            schema:
              - name: temperature_points
                properties:
                  - name: reading_id
                    logicalType: integer
                    transformSourceObjects: ['./source/contract.yaml#/schema/sensor_readings']
                    transformLogic: 'expressif:: .id'
            """.Replace("value: ndjson", $"value: {format}"));

        await WithServedAsset(path, "temperature_points", async (http, asset) =>
        {
            if (format == "ndjson")
                Assert.That(await ReadNdjson(http, asset.GetProperty("dataUrl").GetString()), Is.EqualTo(new[] { """{"reading_id":"1"}""" }));
            using var consumer = new CliWorkspace();
            var consumerPath = consumer.Write("output.odcs.yaml", (await File.ReadAllTextAsync(path))
                .Replace("http://localhost:58012/points", new Uri(http.BaseAddress!, asset.GetProperty("dataUrl").GetString()!).AbsoluteUri));
            var preview = await CliWorkspace.Run("data", "preview", consumerPath, "--asset", "temperature_points",
                "--server", "temperature_api", "--limit", "2", "--output-format", "json");
            Assert.That(preview.ExitCode, Is.Zero, preview.Error);
            using var json = JsonDocument.Parse(preview.Output);
            Assert.That(json.RootElement.GetProperty("rows")[0][0].GetInt64(), Is.EqualTo(1));
        }, "--publish-server", "temperature_api", "--port", "0");
    }

    [TestCase("missing", "http://localhost:58012/points", "ndjson", "unique ODCS server")]
    [TestCase("local_csv", "http://localhost:58012/points", "ndjson", "unique ODCS server")]
    [TestCase("temperature_api", "ftp://localhost:58012/points", "ndjson", "absolute HTTP URL")]
    [TestCase("temperature_api", "http://localhost:58012/assets", "ndjson", "literal route")]
    [TestCase("temperature_api", "http://localhost:58012/points", "unknown", "Packata format property")]
    public async Task InvalidPublicationFailsBeforeReadiness(string server, string url, string format, string diagnostic)
    {
        using var workspace = new CliWorkspace();
        var path = WritePublication(workspace, url, format);
        var result = await CliWorkspace.Run("data", "serve", path, "--asset", "readings", "--publish-server", server);
        Assert.That(result.ExitCode, Is.EqualTo(2));
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.Contain("CLI140").And.Contain(diagnostic));
    }

    private static string WritePublication(CliWorkspace workspace, string url, string format)
        => workspace.Write("publication.odcs.yaml", $$"""
            apiVersion: v3.2.0
            kind: DataContract
            id: sensor-timeseries
            version: '1.0.0'
            status: draft
            servers:
              - {server: local_csv, type: local, path: './', format: csv}
              - server: temperature_api
                type: api
                location: '{{url}}'
                customProperties:
                  - {vendor: packata, property: format, value: '{{format}}'}
            schema:
              - name: readings
                physicalName: readings.csv
                properties: [{name: id, logicalType: integer}]
              - name: another
                physicalName: another.csv
                properties: [{name: id, logicalType: integer}]
            """);

    [TestCase(false)]
    [TestCase(true)]
    public async Task ServesDerivedCsvWithTheSourceDialectAndProjection(bool useGlob)
    {
        using var workspace = new CliWorkspace();
        const string january = "readings/2025-01.csv";
        const string header = "site_id;temperature_c;sample_time;sample_date;operating_mode;sensor_id\n";
        workspace.Write(january, header + "SITE01;13.23;14:30:45;2025-01-01;normal;S1\n");
        if (useGlob) workspace.Write("readings/2025-02.csv", header + "SITE02;14.75;01:02:03;2025-02-01;idle;S2\n");
        var path = workspace.Write("temperature-points.odcs.yaml", $$"""
            apiVersion: v3.2.0
            kind: DataContract
            id: sensor-timeseries
            version: '1.0.0'
            status: draft
            servers:
              - server: local_csv
                type: local
                path: '{{(useGlob ? "readings/*.csv" : "./")}}'
                format: csv
                customProperties:
                  - {vendor: packata, property: delimiter, value: ';'}
                  - {vendor: packata, property: header, value: true}
                  - {vendor: packata, property: lineTerminator, value: "\n"}
            schema:
              - name: sensor_readings
                {{(useGlob ? "" : $"physicalName: {january}")}}
                properties:
                  - {name: sample_date, logicalType: date}
                  - {name: sample_time, logicalType: time}
                  - {name: temperature_c, logicalType: number}
                  - {name: sensor_id, logicalType: string}
                  - {name: site_id, logicalType: string}
                  - {name: operating_mode, logicalType: string}
              - name: temperature_points
                properties:
                  - {name: sensor_id, logicalType: string}
                  - {name: site_id, logicalType: string}
                  - {name: operating_mode, logicalType: string}
                  - name: Timestamp
                    logicalType: timestamp
                    logicalTypeOptions: {timezone: false}
                    transformSourceObjects: [sensor_readings]
                    transformLogic: >-
                      expressif:: .sample_date | text-to-datetime("yyyy-MM-dd") | set-time(.sample_time)
                  - name: Value
                    logicalType: number
                    logicalTypeOptions: {precision: 6, scale: 2}
                    transformSourceObjects: [sensor_readings]
                    transformLogic: 'expressif:: .temperature_c'
            """);

        await WithServedAsset(path, "temperature_points", async (http, asset) =>
        {
            var columns = new[] { "sensor_id", "site_id", "operating_mode", "Timestamp", "Value" };
            using var schema = await http.GetFromJsonAsync<JsonDocument>(asset.GetProperty("schemaUrl").GetString());
            Assert.That(schema!.RootElement.GetProperty("columns").EnumerateArray().Select(column => column.GetProperty("name").GetString()),
                Is.EqualTo(columns));

            var dataUrl = asset.GetProperty("dataUrl").GetString();
            var januaryRow = """{"sensor_id":"S1","site_id":"SITE01","operating_mode":"normal","Timestamp":"2025-01-01T14:30:45.0000000","Value":"13.23"}""";
            var februaryRow = """{"sensor_id":"S2","site_id":"SITE02","operating_mode":"idle","Timestamp":"2025-02-01T01:02:03.0000000","Value":"14.75"}""";
            Assert.That(await ReadNdjson(http, dataUrl), Is.EqualTo(useGlob ? new[] { januaryRow, februaryRow } : [januaryRow]));

            workspace.Write(january, header + "SITE01;16.50;16:00:00;2025-01-01;normal;S1\n");
            januaryRow = """{"sensor_id":"S1","site_id":"SITE01","operating_mode":"normal","Timestamp":"2025-01-01T16:00:00.0000000","Value":"16.50"}""";
            Assert.That(await ReadNdjson(http, dataUrl), Is.EqualTo(useGlob ? new[] { januaryRow, februaryRow } : [januaryRow]));
        }, "--formats", "ndjson");
    }

    [Test]
    public async Task ServesExternalUnitConversion()
    {
        using var workspace = new CliWorkspace();
        var path = UnitConversionFixture.Write(workspace);
        await WithServedAsset(path, "converted", async (http, asset) =>
        {
            var rows = await ReadNdjson(http, asset.GetProperty("dataUrl").GetString());
            Assert.That(rows, Has.Length.EqualTo(2));
            using var first = JsonDocument.Parse(rows[0]);
            Assert.That(decimal.Parse(first.RootElement.GetProperty("power").GetString()!, System.Globalization.CultureInfo.InvariantCulture), Is.EqualTo(1.5m));
            Assert.That(first.RootElement.GetProperty("label").GetString(), Is.EqualTo("first"));
        }, "--formats", "ndjson");
    }
    internal static async Task<string[]> ReadNdjson(HttpClient http, string? url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/x-ndjson");
        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That((int)response.StatusCode, Is.EqualTo(200), body);
        Assert.That(response.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/x-ndjson"));
        Assert.That((await http.GetFromJsonAsync<TransferStatus>(response.Headers.GetValues("Packata-Completion").Single()))!.State,
            Is.EqualTo("complete"));
        return body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static async Task WithServedAsset(string path, string assetId, Func<HttpClient, JsonElement, Task> verify, params string[] options)
    {
        string[] defaults = options.Contains("--publish-server") ? [] : ["--binding", "0", "--port", "0"];
        await WithService(["data", "serve", path, "--asset", assetId, "--batch-size", "1", .. defaults, .. options], async (http, assets) =>
        {
            var asset = assets[0];
            Assert.That(asset.GetProperty("assetId").GetString(), Is.EqualTo(assetId));
            Assert.That(asset.TryGetProperty("productPort", out _), Is.False);
            await verify(http, asset);
        });
    }

    internal static async Task WithService(string[] arguments, Func<HttpClient, JsonElement, Task> verify)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.That(line, Is.Not.Null, process.HasExited ? await errors : "No readiness received.");
            using var readiness = JsonDocument.Parse(line!);
            Assert.That(readiness.RootElement.GetProperty("event").GetString(), Is.EqualTo("ready"));
            var baseUrl = readiness.RootElement.GetProperty("baseUrl").GetString();
            using var http = new HttpClient { BaseAddress = new(baseUrl!), Timeout = TimeSpan.FromSeconds(10) };
            await verify(http, readiness.RootElement.GetProperty("assets"));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }
}
