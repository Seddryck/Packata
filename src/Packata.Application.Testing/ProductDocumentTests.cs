using System.Text.Json.Nodes;
using NUnit.Framework;
using Packata.Application.Products;
using Packata.Application.Validation;
using Packata.Core.Products;

namespace Packata.Application.Testing;

public sealed class ProductDocumentTests
{
    [TestCase("customer-data-product")]
    [TestCase("deprecated-data-product")]
    [TestCase("simple-data-product")]
    [TestCase("variables")]
    [TestCase("vendor-custom-properties")]
    public void OfficialExamplesRoundTrip(string name)
    {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Resources", "Odps", name + ".odps.yaml");
        var text = File.ReadAllText(path);
        var original = ProductDocumentService.Inspect(text);
        Assert.That(original.Valid, Is.True, string.Join("\n", original.Diagnostics));
        var json = ProductDocumentService.Write(original.Document!, json: true);
        var fromJson = ProductDocumentService.Inspect(json);
        var fromYaml = ProductDocumentService.Inspect(ProductDocumentService.Write(fromJson.Document!));
        Assert.That(fromJson.Valid, Is.True, string.Join("\n", fromJson.Diagnostics));
        Assert.That(fromYaml.Valid, Is.True, string.Join("\n", fromYaml.Diagnostics));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(json), DescriptorValidation.ProjectYaml(ContractSyntax.Parse(text).Root)), Is.True);
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(json),
            JsonNode.Parse(ProductDocumentService.Write(fromYaml.Document!, json: true))), Is.True);
        Assert.That(DescriptorFormat.Detect(text), Is.EqualTo("odps"));
        Assert.Throws<FormatException>(() => ContractDocument.Parse(text));
        Assert.Throws<FormatException>(() => ContractDocument.Parse(json));
        Assert.That(DescriptorValidation.Validate(text).Valid, Is.True);
    }

    [Test]
    public void MapsPortsDependenciesAndManagementInterfaces()
    {
        var product = ProductDocumentService.Inspect(Product).Product!;
        Assert.That(product.Identity.Id, Is.EqualTo("weather"));
        Assert.That(product.Identity.Name, Is.EqualTo("Weather analytics"));
        Assert.That(product.Identity.Version, Is.EqualTo("3.0.0"));
        Assert.That(product.Identity.Status, Is.EqualTo("active"));
        Assert.That(product.Identity.Deprecated, Is.True);
        Assert.That(product.Metadata.Domain, Is.EqualTo("weather"));
        Assert.That(product.Metadata.Purpose, Is.EqualTo("Daily forecasts"));
        Assert.That(product.Metadata.Tags, Is.EqualTo(new[] { "weather" }));
        Assert.That(product.Ports[0].Deprecated, Is.True);
        Assert.That(product.Ports[2].Deprecated, Is.True);
        Assert.That(product.Ports[3].Deprecated, Is.False);
        Assert.That(product.ManagementPorts.Single().Deprecated, Is.True);
        var sbom = product.Ports[2].Software.Single();
        Assert.That(sbom.Id, Is.EqualTo("build"));
        Assert.That(sbom.Type, Is.EqualTo("external"));
        Assert.That(sbom.Url, Is.EqualTo("https://example.invalid/sbom.json"));
        Assert.That(product.Ports.Select(port => port.Direction), Is.EqualTo(new[] { PortDirection.Input, PortDirection.Input, PortDirection.Output, PortDirection.Output }));
        Assert.That(product.Ports[0].Version, Is.EqualTo(product.Ports[0].Contract!.Version));
        Assert.That(product.Ports[2].Dependencies.Single().Id, Is.EqualTo("readings"));
        Assert.That(product.ManagementPorts.Single().Name, Is.EqualTo("health"));
        Assert.That(product.Ports[3].Contract, Is.Null);
    }

    [TestCase("v1.0.0", "DataProduct", "ODPS_VERSION")]
    [TestCase("v1.1.0", "DataContract", "ODPS_KIND")]
    public void RejectsUnsupportedKindAndVersion(string version, string kind, string code)
    {
        var product = ProductDocumentService.Inspect($"apiVersion: {version}\nkind: {kind}\nid: p\noutputPorts: [{{name: out}}]");
        Assert.That(product.Valid, Is.False);
        Assert.That(product.Diagnostics.Select(item => item.Code), Does.Contain(code));
    }

    [TestCase("[]", "ODPS_OUTPUT")]
    [TestCase("[{name: same}, {name: same}]", "ODPS_PORT_KEY")]
    [TestCase("[{name: first, id: x}, {name: second, id: x}]", "ODPS_PORT_ID")]
    public void RejectsInvalidOutputPorts(string ports, string code)
    {
        var result = ProductDocumentService.Inspect($"apiVersion: v1.1.0\nkind: DataProduct\nid: p\noutputPorts: {ports}");
        Assert.That(result.Valid, Is.False);
        Assert.That(result.Diagnostics.Select(item => item.Code), Does.Contain(code));
    }

    [Test]
    public void AllowsOptionalIdsContractsAndVersions()
    {
        var result = ProductDocumentService.Inspect("apiVersion: v1.1.0\nkind: DataProduct\nid: p\noutputPorts: [{name: out}, {name: out, version: '2'}]");
        Assert.That(result.Valid, Is.True, string.Join("\n", result.Diagnostics));
    }

    [Test]
    public void FormattedUnresolvedVariablesRoundTripWithoutChangingOtherAssertions()
    {
        const string text = """
            apiVersion: v1.1.0
            kind: DataProduct
            id: p
            productCreatedTs: '${CREATED_AT}'
            outputPorts:
            - name: output
              sbom:
              - url: '${SBOM_URL:-https://example.invalid/sbom.json}'
            managementPorts:
            - name: health
              content: observability
              url: 'https://${API_HOST}/health'
            - name: metrics
              content: observability
              url: '${MGMT_URL}'
            team:
              members:
              - username: owner
                dateIn: '${START_DATE}'
            """;
        var inspection = ProductDocumentService.Inspect(text);
        Assert.That(inspection.Valid, Is.True, string.Join("\n", inspection.Diagnostics));
        Assert.That(inspection.Product!.ManagementPorts.Single(port => port.Name == "health").Url, Is.EqualTo("https://${API_HOST}/health"));
        Assert.That(inspection.Product!.ManagementPorts.Single(port => port.Name == "metrics").Url, Is.EqualTo("${MGMT_URL}"));
        Assert.That(inspection.Product.Ports.Single().Software.Single().Url, Is.EqualTo("${SBOM_URL:-https://example.invalid/sbom.json}"));
        Assert.That(DescriptorValidation.Validate(text, "odps").Valid, Is.True);
        var json = ProductDocumentService.Write(inspection.Document!, json: true);
        var fromJson = ProductDocumentService.Inspect(json);
        var fromYaml = ProductDocumentService.Inspect(ProductDocumentService.Write(fromJson.Document!));
        Assert.That(fromJson.Valid, Is.True, string.Join("\n", fromJson.Diagnostics));
        Assert.That(fromYaml.Valid, Is.True, string.Join("\n", fromYaml.Diagnostics));
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(json), DescriptorValidation.ProjectYaml(ContractSyntax.Parse(text).Root)), Is.True);
        Assert.That(JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(ProductDocumentService.Write(fromYaml.Document!, json: true))), Is.True);

        var invalidUri = ProductDocumentService.Inspect(text.Replace("https://${API_HOST}/health", "not a URI"));
        Assert.That(invalidUri.Valid, Is.False);
        Assert.That(invalidUri.Diagnostics.Any(item => item.SourcePath == "$/managementPorts/0/url"), Is.True);
        var invalidBoolean = ProductDocumentService.Inspect(text.Replace("id: p", "id: p\ndeprecated: '${DEPRECATED}'"));
        Assert.That(invalidBoolean.Valid, Is.False);
        Assert.That(invalidBoolean.Diagnostics.Any(item => item.SourcePath == "$/deprecated"), Is.True);
        var malformedVariable = ProductDocumentService.Inspect(text.Replace("https://${API_HOST}/health", "${INVALID-NAME}"));
        Assert.That(malformedVariable.Valid, Is.False);
    }

    [TestCase("outputPorts: [{}]", "VAL_SCHEMA")]
    [TestCase("outputPorts: [{name: out}]\ninputPorts: [{}]", "VAL_SCHEMA")]
    [TestCase("outputPorts: [{name: out}]\nmanagementPorts: [{content: observability}]", "VAL_SCHEMA")]
    [TestCase("inputPorts: [{name: in}]", "ODPS_OUTPUT")]
    public void RejectsMissingPortNamesAndOutputPorts(string ports, string expected)
    {
        var result = ProductDocumentService.Inspect("apiVersion: v1.1.0\nkind: DataProduct\nid: p\n" + ports);
        Assert.That(result.Valid, Is.False);
        Assert.That(result.Diagnostics.Select(item => item.Code), Does.Contain(expected));
    }

    [Test]
    public async Task ResolvesContractsWithMultipleAssetsAndDependencies()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(root, "contracts")).FullName;
            var productPath = Path.Combine(root, "product.yaml");
            await File.WriteAllTextAsync(productPath, Product);
            foreach (var id in new[] { "readings", "locations", "derived" })
                await File.WriteAllTextAsync(Path.Combine(directory, id + ".yaml"), Contract(id, "1.0.0"));
            var bindings = new Dictionary<string, string>
            {
                ["readings@1.0.0"] = "contracts/readings.yaml",
                ["locations"] = "contracts/locations.yaml",
                ["derived"] = "contracts/derived.yaml"
            };
            var result = await ProductResolutionService.ResolveAsync(productPath, bindings);
            Assert.That(result.Complete, Is.True, string.Join("\n", result.Diagnostics));
            Assert.That(result.Ports[1].Contract!.Contract.Assets, Has.Count.EqualTo(2));
            Assert.That(result.Ports[2].Dependencies.Single().Contract.Identity.Id, Is.EqualTo("readings"));
            Assert.That(result.Ports[0].Contract!.BaseUri.LocalPath, Is.EqualTo(directory + Path.DirectorySeparatorChar));
            Assert.That(result.Ports[3].Contract, Is.Null);
            var selection = await ProductResolutionService.ResolveAsync(productPath, bindings,
                selection: new(PortDirection.Output, Name: "derived", Version: "1.0.0"));
            Assert.That(selection.Complete, Is.True);
            Assert.That(selection.Ports.Single().Port.Name, Is.EqualTo("derived"));
            var wrongDirection = await ProductResolutionService.ResolveAsync(productPath, bindings,
                selection: new(PortDirection.Input, Name: "derived"));
            Assert.That(wrongDirection.Diagnostics.Select(item => item.Code), Does.Contain("ODPS_PORT_SELECTION"));
            var copied = Directory.CreateDirectory(Path.Combine(root, "relocated")).FullName;
            Directory.CreateDirectory(Path.Combine(copied, "contracts"));
            File.Copy(productPath, Path.Combine(copied, "product.yaml"));
            foreach (var file in Directory.GetFiles(directory))
                File.Copy(file, Path.Combine(copied, "contracts", Path.GetFileName(file)));
            var relocated = await ProductResolutionService.ResolveAsync(Path.Combine(copied, "product.yaml"), bindings);
            Assert.That(relocated.Complete, Is.True, string.Join("\n", relocated.Diagnostics));
            Assert.That(relocated.Ports[0].Contract!.BaseUri.LocalPath, Is.EqualTo(Path.Combine(copied, "contracts") + Path.DirectorySeparatorChar));
            var remoteBindings = new Dictionary<string, string>(bindings) { ["readings@1.0.0"] = "https://example.invalid/readings.yaml" };
            var calls = 0;
            var remote = await ProductResolutionService.ResolveAsync(productPath, remoteBindings, (uri, token) =>
            {
                calls++;
                Assert.That(uri.AbsoluteUri, Is.EqualTo("https://example.invalid/readings.yaml"));
                return Task.FromResult(Contract("readings", "1.0.0"));
            });
            Assert.That(remote.Complete, Is.True, string.Join("\n", remote.Diagnostics));
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(remote.Ports[0].Contract!.BaseUri.AbsoluteUri, Is.EqualTo("https://example.invalid/"));
            var untrusted = await ProductResolutionService.ResolveAsync(productPath, remoteBindings);
            Assert.That(untrusted.Diagnostics.Select(item => item.Code), Does.Contain("ODPS_CONTRACT_UNTRUSTED"));
            await File.WriteAllTextAsync(Path.Combine(directory, "readings.yaml"), Contract("readings", "2.0.0"));
            var mismatch = await ProductResolutionService.ResolveAsync(productPath, bindings);
            Assert.That(mismatch.Diagnostics.Select(item => item.Code), Does.Contain("ODPS_CONTRACT_VERSION"));
            await File.WriteAllTextAsync(Path.Combine(directory, "readings.yaml"), Contract("wrong-id", "1.0.0"));
            var wrongId = await ProductResolutionService.ResolveAsync(productPath, bindings);
            Assert.That(wrongId.Diagnostics.Select(item => item.Code), Does.Contain("ODPS_CONTRACT_ID"));
            File.Delete(Path.Combine(directory, "locations.yaml"));
            var inaccessible = await ProductResolutionService.ResolveAsync(productPath, bindings);
            Assert.That(inaccessible.Diagnostics.Select(item => item.Code), Does.Contain("RES_READ"));
            bindings.Remove("locations");
            var missing = await ProductResolutionService.ResolveAsync(productPath, bindings);
            Assert.That(missing.Diagnostics.Select(item => item.Code), Does.Contain("ODPS_CONTRACT_MISSING"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task ResolvesDifferentVersionsOfTheSameNamedPort()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "product.yaml");
            await File.WriteAllTextAsync(path, """
                apiVersion: v1.1.0
                kind: DataProduct
                id: p
                outputPorts:
                - name: versioned
                  id: first
                  contractId: dataset
                  version: 1.0.0
                - name: versioned
                  id: second
                  contractId: dataset
                  version: 2.0.0
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "first.yaml"), Contract("dataset", "1.0.0"));
            await File.WriteAllTextAsync(Path.Combine(root, "second.yaml"), Contract("dataset", "2.0.0"));
            var bindings = new Dictionary<string, string>
            {
                ["dataset@1.0.0"] = "first.yaml",
                ["dataset@2.0.0"] = "second.yaml"
            };
            var all = await ProductResolutionService.ResolveAsync(path, bindings);
            Assert.That(all.Complete, Is.True, string.Join("\n", all.Diagnostics));
            Assert.That(all.Ports.Select(port => port.Contract!.Contract.Identity.Version),
                Is.EqualTo(new[] { "1.0.0", "2.0.0" }));
            Assert.That(all.Ports.Select(port => port.Contract!.Contract.Identity.Id), Is.All.EqualTo("dataset"));

            var ambiguous = await ProductResolutionService.ResolveAsync(path, bindings,
                selection: new(PortDirection.Output, Name: "versioned"));
            Assert.That(ambiguous.Complete, Is.False);
            Assert.That(ambiguous.Diagnostics.Single().Message, Does.Contain("ambiguous"));
            var byId = await ProductResolutionService.ResolveAsync(path, bindings,
                selection: new(PortDirection.Output, Id: "second"));
            Assert.That(byId.Complete, Is.True);
            Assert.That(byId.Ports.Single().Contract!.Contract.Identity.Version, Is.EqualTo("2.0.0"));
            var byVersion = await ProductResolutionService.ResolveAsync(path, bindings,
                selection: new(PortDirection.Output, Name: "versioned", Version: "1.0.0"));
            Assert.That(byVersion.Complete, Is.True);
            Assert.That(byVersion.Ports.Single().Contract!.Contract.Identity.Version, Is.EqualTo("1.0.0"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static string Contract(string id, string version) => $$"""
        apiVersion: v3.2.0
        kind: DataContract
        id: {{id}}
        name: {{id}}
        version: {{version}}
        status: active
        schema:
        - name: first
          properties:
          - name: id
            logicalType: string
        - name: second
          properties:
          - name: id
            logicalType: string
        """;

    private const string Product = """
        kind: DataProduct
        apiVersion: v1.1.0
        id: weather
        name: Weather analytics
        version: 3.0.0
        status: active
        deprecated: true
        domain: weather
        description:
          purpose: Daily forecasts
        tags: [weather]
        inputPorts:
        - name: readings
          contractId: readings
          version: 1.0.0
          deprecated: true
        - name: locations
          contractId: locations
        outputPorts:
        - name: derived
          contractId: derived
          version: 1.0.0
          deprecated: true
          inputContracts:
          - id: readings
            version: 1.0.0
          sbom:
          - id: build
            type: external
            url: https://example.invalid/sbom.json
        - name: future
        managementPorts:
        - name: health
          content: observability
          deprecated: true
          url: https://example.invalid/health
        """;
}
