using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using NUnit.Framework;

namespace Packata.Cli.Testing;

public sealed class ProductOutputCommandTests
{
    private static readonly string[] Contracts =
    [
        "--contract", "points@2.0.0=outputs/points.yaml",
        "--contract", "readings=inputs/readings.yaml",
        "--contract", "locations=inputs/locations.yaml"
    ];

    private static string Sample(string file) =>
        File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "weather", file));

    private static string WriteProduct(CliWorkspace workspace, string? output = null)
    {
        foreach (var file in new[] { "inputs/readings.csv", "inputs/readings.yaml", "inputs/locations.csv", "inputs/locations.yaml" })
            workspace.Write(file, Sample(file));
        workspace.Write("outputs/points.yaml", output ?? Sample("outputs/points.yaml"));
        return workspace.Write("weather.yaml", Sample("weather.odps.yaml"));
    }

    [TestCase("ndjson")]
    [TestCase("arrow")]
    public async Task PublishesOnlyTheSelectedPortAndPreviewsLocallyAndWithoutProducerFiles(string format)
    {
        using var workspace = new CliWorkspace();
        var output = Sample("outputs/points.yaml").Replace("value: ndjson", $"value: {format}");
        var path = WriteProduct(workspace, output);
        var local = await CliWorkspace.Run("product", "preview", path, "--port", "temperature-api",
            "--output-format", "json", "--limit", "3");
        Assert.That(local.ExitCode, Is.Zero, local.Error);
        using var sample = JsonDocument.Parse(local.Output);
        Assert.That(sample.RootElement.GetProperty("columns").EnumerateArray().Select(item => item.GetString()),
            Is.EqualTo(new[] { "site", "celsius" }));
        Assert.That(sample.RootElement.GetProperty("rows")[0][1].GetInt32(), Is.EqualTo(17));

        await ServeCommandTests.WithService(["product", "serve", path, "--port-id", "temperature-api",
            "--listen-port", "0", "--batch-size", "1"], async (http, assets) =>
        {
            Assert.That(assets.GetArrayLength(), Is.EqualTo(1));
            var asset = assets[0];
            Assert.That(asset.GetProperty("assetId").GetString(), Is.EqualTo("temperatures"));
            Assert.That(asset.GetProperty("contractId").GetString(), Is.EqualTo("points"));
            Assert.That(asset.GetProperty("contractVersion").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(asset.GetProperty("dataUrl").GetString(), Is.EqualTo("/temperatures"));
            var port = asset.GetProperty("productPort");
            Assert.That(port.GetProperty("productId").GetString(), Is.EqualTo("weather"));
            Assert.That(port.GetProperty("productVersion").GetString(), Is.EqualTo("3.0.0"));
            Assert.That(port.GetProperty("portId").GetString(), Is.EqualTo("temperature-api"));
            Assert.That(port.GetProperty("portName").GetString(), Is.EqualTo("Temperatures"));
            Assert.That(port.GetProperty("portVersion").GetString(), Is.EqualTo("2.0.0"));
            Assert.That(assets.GetRawText(), Does.Not.Contain("readings").And.Not.Contain(workspace.Path));
            var discovery = await http.GetFromJsonAsync<JsonElement>("/assets");
            Assert.That(discovery.GetRawText(), Is.EqualTo(assets.GetRawText()));
            using var hidden = await http.GetAsync($"/assets/{asset.GetProperty("id").GetString()}/data");
            Assert.That(hidden.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            if (format == "ndjson")
            {
                var lines = await ServeCommandTests.ReadNdjson(http, "/temperatures");
                Assert.That(lines, Is.EqualTo(new[] { """{"site":"BE01","celsius":"17"}""", """{"site":"BE02","celsius":"14"}""" }));
            }

            using var consumer = new CliWorkspace();
            var product = consumer.Write("weather.yaml", Sample("weather.odps.yaml"));
            consumer.Write("published.yaml", output.Replace("http://127.0.0.1:58012/", http.BaseAddress!.AbsoluteUri));
            var remote = await CliWorkspace.Run("product", "preview", product, "--port", "temperature-api", "--remote",
                "--contract", "points=published.yaml", "--output-format", "json", "--limit", "3");
            Assert.That(remote.ExitCode, Is.Zero, remote.Error);
            Assert.That(remote.Output, Is.EqualTo(local.Output));
            Assert.That(remote.Error, Is.Empty);
            var missing = await CliWorkspace.Run("product", "preview", product, "--port", "temperature-api",
                "--contract", "points=published.yaml");
            Assert.That(missing.ExitCode, Is.Not.Zero);
            Assert.That(missing.Error, Does.Contain("Local preview").And.Contain("RES_READ"));
        });
    }

    [Test]
    public async Task UnversionedPortUsesGeneratedRoutesAndKeepsContractVersion()
    {
        using var workspace = new CliWorkspace();
        WriteProduct(workspace);
        var product = Sample("weather.odps.yaml").Replace("name: Sites", "name: 'Sites token=hidden'");
        var path = workspace.Write("sites.yaml", product);
        await ServeCommandTests.WithService(["product", "serve", path, "--port", "site-catalog"], async (http, assets) =>
        {
            var asset = assets[0];
            Assert.That(asset.GetProperty("contractVersion").GetString(), Is.EqualTo("1.0.0"));
            Assert.That(asset.GetProperty("productPort").GetProperty("portVersion").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(asset.GetRawText(), Does.Not.Contain("hidden").And.Not.Contain("locations.csv"));
            var dataUrl = asset.GetProperty("dataUrl").GetString();
            Assert.That(dataUrl, Does.StartWith("/assets/"));
            Assert.That(await ServeCommandTests.ReadNdjson(http, dataUrl), Has.Length.EqualTo(2));
        });
        var remote = await CliWorkspace.Run("product", "preview", path, "--port", "site-catalog", "--remote");
        Assert.That(remote.ExitCode, Is.Not.Zero);
        Assert.That(remote.Output, Is.Empty);
        Assert.That(remote.Error, Does.Contain("Remote preview").And.Contain("API server"));
    }

    [Test]
    public async Task SelectsOtherPortAndLimitsColumnsAndRows()
    {
        using var workspace = new CliWorkspace();
        var path = WriteProduct(workspace);
        var preview = await CliWorkspace.Run("product", "preview", path, "--port", "site-catalog", "--limit", "1",
            "--columns", "city", "--contract", "locations=inputs/locations.yaml", "--output-format", "csv");
        Assert.That(preview.ExitCode, Is.Zero, preview.Error);
        Assert.That(preview.Output.ReplaceLineEndings("\n"), Is.EqualTo("city\nBrussels\n"));
    }

    private const string Multiple = """
        apiVersion: v3.2.0
        kind: DataContract
        id: points
        version: 2.0.0
        status: active
        servers:
          - {server: local_csv, type: local, path: './', format: csv}
          - server: first_api
            type: api
            location: http://localhost:58012/first
            customProperties:
              - {vendor: packata, property: format, value: ndjson}
          - server: second_api
            type: api
            location: http://localhost:58012/second
            customProperties:
              - {vendor: packata, property: format, value: avro}
        schema:
          - name: first
            physicalName: private.csv
            properties: [{name: id, logicalType: integer}]
          - name: second
            properties:
              - name: value
                logicalType: integer
                transformSourceObjects: ['../inputs/readings.yaml#/schema/sensor_readings']
                transformLogic: 'expressif:: .temperature_c'
          - name: internal
            physicalName: internal.csv
            properties: [{name: id, logicalType: integer}]
        """;

    [Test]
    public async Task RoutesOnlyExplicitAssetsWithIndependentFormatsAndSourceBases()
    {
        using var workspace = new CliWorkspace();
        var path = WriteProduct(workspace, Multiple);
        workspace.Write("outputs/private.csv", "id\r\n42\r\n");
        await ServeCommandTests.WithService(["product", "serve", path, "--port", "temperature-api", .. Contracts,
            "--route", "first=first_api", "--route", "second=second_api", "--listen-port", "0"], async (http, assets) =>
        {
            Assert.That(assets.EnumerateArray().Select(item => item.GetProperty("assetId").GetString()),
                Is.EqualTo(new[] { "first", "second" }));
            Assert.That(assets.GetRawText(), Does.Not.Contain("private.csv").And.Not.Contain("internal.csv"));
            Assert.That(await ServeCommandTests.ReadNdjson(http, "/first"), Is.EqualTo(new[] { """{"id":"42"}""" }));
            using var response = await http.GetAsync("/second");
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
            Assert.That(response.Content.Headers.ContentType!.MediaType, Is.EqualTo("application/avro"));
            using var request = new HttpRequestMessage(HttpMethod.Get, "/second");
            request.Headers.Accept.ParseAdd("application/x-ndjson");
            using var wrong = await http.SendAsync(request);
            Assert.That(wrong.StatusCode, Is.EqualTo(HttpStatusCode.NotAcceptable));
        });
    }

    [Test]
    public async Task DeclaredPortRoutesRestrictWhatCanBeServed()
    {
        using var workspace = new CliWorkspace();
        WriteProduct(workspace, Multiple);
        workspace.Write("outputs/private.csv", "id\r\n42\r\n");
        var product = Sample("weather.odps.yaml").Replace("    inputContracts:", """
                customProperties:
                  - vendor: packata
                    property: routes
                    value: {first: first_api}
                inputContracts:
            """);
        var path = workspace.Write("selection.yaml", product);
        await ServeCommandTests.WithService(["product", "serve", path, "--port", "temperature-api", "--listen-port", "0"],
            async (http, assets) =>
            {
                Assert.That(assets.GetArrayLength(), Is.EqualTo(1));
                Assert.That(await ServeCommandTests.ReadNdjson(http, "/first"), Has.Length.EqualTo(1));
                using var second = await http.GetAsync("/second");
                Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            });
        var hidden = await CliWorkspace.Run("product", "preview", path, "--port", "temperature-api", "--asset", "internal");
        Assert.That(hidden.ExitCode, Is.Not.Zero);
        Assert.That(hidden.Error, Does.Contain("exposed by this output port"));
    }

    [TestCase("sensors", "ODPS_PORT_SELECTION")]
    [TestCase("Temperatures", "ODPS_PORT_SELECTION")]
    [TestCase("unknown", "ODPS_PORT_SELECTION")]
    [TestCase("temperature-api", "ODPS_CONTRACT_MISSING")]
    public async Task RejectsWrongDirectionNamesAndMissingContractsBeforeReadiness(string port, string diagnostic)
    {
        using var workspace = new CliWorkspace();
        var path = workspace.Write("weather.yaml", Sample("weather.odps.yaml").Replace("vendor: packata", "vendor: other"));
        var result = await CliWorkspace.Run("product", "serve", path, "--port", port, "--listen-port", "0");
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.Contain(diagnostic));
    }

    [TestCase("v1.1.0", "v1.0.0", "ODPS_VERSION")]
    [TestCase("points: outputs/points.yaml", "points: false", "ODPS_CONTRACT_LOCATION")]
    [TestCase("points: outputs/points.yaml", "points: https://example.invalid/path.yaml", "RES_UNSUPPORTED")]
    [TestCase("contractId: points", "contractId: unknown", "ODPS_CONTRACT_MISSING")]
    [TestCase("version: 2.0.0", "version: 2.1.0", "ODPS_CONTRACT_VERSION")]
    [TestCase("    contractId: points", "", "ODPS_CONTRACT_MISSING")]
    public async Task InvalidProductOrOutputContractFailsBeforeReadiness(string before, string after, string diagnostic)
    {
        using var workspace = new CliWorkspace();
        WriteProduct(workspace);
        var path = workspace.Write("invalid.yaml", Sample("weather.odps.yaml").Replace(before, after));
        var result = await CliWorkspace.Run("product", "serve", path, "--port", "temperature-api", "--listen-port", "0");
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.Contain(diagnostic));
    }

    [TestCase("/second", "/FIRST/", "distinct routes")]
    [TestCase("58012/second", "58013/second", "one host")]
    [TestCase("/second", "/assets/hidden", "literal route")]
    [TestCase("value: avro", "value: xml", "Packata format")]
    [TestCase("vendor: packata", "vendor: other", "Packata format")]
    [TestCase("/second", "/second?token=private-value", "absolute HTTP")]
    [TestCase("format: csv", "format: xml", "reader")]
    [TestCase("name: value", "name: invalid-name", "representation")]
    [TestCase("  - {server: local_csv, type: local, path: './', format: csv}", "", "binding")]
    public async Task InvalidPublicationFailsWithoutReadiness(string before, string after, string diagnostic)
    {
        using var workspace = new CliWorkspace();
        var path = WriteProduct(workspace, Multiple.Replace(before, after));
        var result = await CliWorkspace.Run(["product", "serve", path, "--port", "temperature-api", .. Contracts,
            "--route", "first=first_api", "--route", "second=second_api", "--listen-port", "0"]);
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.Contain(diagnostic).And.Not.Contain("private-value"));
    }

    [TestCase("--asset")]
    [TestCase("--route", "--asset", "first")]
    [TestCase("binding", "--route", "first=first_api", "--binding", "1")]
    [TestCase("not found", "--asset", "absent")]
    public async Task RequiresUnambiguousAssetsAndBindings(string diagnostic, params string[] selection)
    {
        using var workspace = new CliWorkspace();
        var path = WriteProduct(workspace, Multiple);
        var result = await CliWorkspace.Run(["product", "serve", path, "--port", "temperature-api", .. Contracts,
            .. selection, "--listen-port", "0"]);
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.Contain(diagnostic));
    }
}
