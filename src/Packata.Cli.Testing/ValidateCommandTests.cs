using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Packata.Cli.Testing;

[TestFixture]
public sealed class ValidateCommandTests
{
    [TestCase("not-an-array", "Failed", "Failed", true)]
    [TestCase("[]", "Passed", "Satisfied", true)]
    [TestCase("[", "Skipped", "Failed", false)]
    public async Task JsonLayerResults_ExposeApplicationPrerequisites(string schema, string state, string prerequisites, bool executed)
    {
        using var workspace = new CliWorkspace();
        var text = "apiVersion: v3.2.0\nkind: DataContract\nid: contract\nversion: 1.0.0\nstatus: draft\nschema: " + schema;
        var path = workspace.Write("contract.yaml", text);
        var result = await CliWorkspace.Run("contract", "validate", path, "--semantic", "--output-format", "json");
        var layer = JObject.Parse(result.Output)["layers"]!.Single();
        Assert.That((string?)layer["state"], Is.EqualTo(state));
        Assert.That((string?)layer["prerequisites"], Is.EqualTo(prerequisites));
        Assert.That((bool?)layer["executed"], Is.EqualTo(executed));
        Assert.That(result.ExitCode, Is.EqualTo(state == "Passed" ? 0 : 1));
    }

    [TestCase("contract.yaml", CliWorkspace.Odcs)]
    [TestCase("datapackage.json", CliWorkspace.PackageJson)]
    [TestCase("datapackage.yaml", CliWorkspace.PackageYaml)]
    public async Task Validate_SupportsBothStandardsWithoutOpeningData(string name, string text)
    {
        using var workspace = new CliWorkspace();
        var path = workspace.Write(name, text);
        var result = await CliWorkspace.Run("contract", "validate", path, "--output-format", "json");
        var json = JObject.Parse(result.Output);
        var application = Packata.Application.Validation.DescriptorValidation.Validate(text, baseUri: new Uri(new Uri(path), "."));
        var expected = Packata.Application.ContractJson.RedactedJson(new { application.Diagnostics, application.Layers, application.Profile });
        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.Zero, result.Error);
            Assert.That((bool?)json["valid"], Is.True);
            Assert.That((int?)json["schemaVersion"], Is.EqualTo(1));
            Assert.That(result.Error, Is.Empty);
            Assert.That(File.ReadAllText(path), Is.EqualTo(text));
            Assert.That(JToken.DeepEquals(json["diagnostics"], expected["diagnostics"]), Is.True);
            Assert.That(JToken.DeepEquals(json["layers"], expected["layers"]), Is.True);
            Assert.That(JToken.DeepEquals(json["profile"], expected["profile"]), Is.True);
        });
    }

    [TestCase("v3.2.0-20260908", "--schema")]
    [TestCase("v3.2.0-20261029", "--schema")]
    [TestCase("v3.2.0-20261029", "--semantic|--schema")]
    public async Task SchemaRevisionMatchesApplicationSelection(string revision, string flags)
    {
        using var workspace = new CliWorkspace();
        var path = workspace.Write("contract.yaml", CliWorkspace.Odcs);
        var arguments = new[] { "contract", "validate", path, "--schema-revision", revision, "--output-format", "json" }
            .Concat(flags.Split('|')).ToArray();
        var result = await CliWorkspace.RunWithEnvironment(new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path }, arguments);
        var json = JObject.Parse(result.Output);
        var application = Packata.Application.Validation.DescriptorProfiles.OdcsSchemaSnapshots.Single(item => item.Id == revision);
        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(json["schemaRevision"]!.Value<string>("id"), Is.EqualTo(application.Id));
        Assert.That(json["schemaRevision"]!.Value<string>("sha256"), Is.EqualTo(application.Sha256));
        Assert.That((bool?)json["officialSchemaValid"], Is.True);
    }

    [Test]
    public async Task RevisionDiscoveryAndRejections()
    {
        using var workspace = new CliWorkspace();
        var contract = workspace.Write("contract.odcs.yaml", CliWorkspace.Odcs);
        var package = workspace.Write("datapackage.json", CliWorkspace.PackageJson);
        var environment = new Dictionary<string, string?> { ["PACKATA_CONFIG_HOME"] = workspace.Path };
        var listing = await CliWorkspace.RunWithEnvironment(environment, "contract", "schema-revisions", "--output-format", "json");
        Assert.That(listing.ExitCode, Is.Zero, listing.Error);
        Assert.That(JObject.Parse(listing.Output)["revisions"]!.Select(item => item.Value<string>("id")),
            Is.EqualTo(Packata.Application.Validation.DescriptorProfiles.OdcsSchemaSnapshots.Select(item => item.Id)));

        var wrongScope = await CliWorkspace.RunWithEnvironment(environment, "contract", "validate", contract,
            "--semantic", "--schema-revision", "v3.2.0-20260908");
        Assert.That(wrongScope.ExitCode, Is.EqualTo(1));
        Assert.That(wrongScope.Error + wrongScope.Output, Does.Contain("requires schema validation").IgnoreCase);
        foreach (var (source, revision) in new[] { (package, "v3.2.0-20260908"), (contract, "v3.2.0-20261118") })
        {
            var unsupported = await CliWorkspace.RunWithEnvironment(environment, "contract", "validate", source,
                "--schema", "--schema-revision", revision, "--output-format", "json");
            Assert.That(unsupported.ExitCode, Is.EqualTo(1));
            Assert.That(JObject.Parse(unsupported.Output)["diagnostics"]![0]!.Value<string>("code"), Is.EqualTo("VAL_SCHEMA_REVISION"));
        }
    }

    [Test]
    public async Task ContractList_ShowsAllBundledRevisionsAndMarksDefault()
    {
        var result = await CliWorkspace.Run("contract", "list");

        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(result.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[]
        {
            "v3.2.0-20260828",
            "v3.2.0-20260908",
            "v3.2.0-20261029",
            "v3.2.0-20261117 (default)"
        }));
    }

    [TestCase("v3.2.0-20260828", false, false)]
    [TestCase("v3.2.0-20260908", false, false)]
    [TestCase("v3.2.0-20261029", false, true)]
    [TestCase("v3.2.0-20261117", true, true)]
    [TestCase(null, true, true)]
    public async Task Validate_UsesTheAssertionsFromTheSelectedRevision(string? revision, bool customTypeAllowed, bool multipleOperatorsAllowed)
    {
        using var workspace = new CliWorkspace();
        const string prefix = """
            {"apiVersion":"v3.2.0","kind":"DataContract","id":"c","version":"1.0.0","status":"draft",
             "schema":[{"name":"users","properties":[{"name":"id","logicalType":"integer"}]
            """;
        var relationship = workspace.Write("relationship.json", prefix + """
            ,"relationships":[{"from":"users.id","to":"users.id","type":"custom"}]}]}
            """);
        var quality = workspace.Write("quality.json", prefix + """
            ,"quality":[{"type":"sql","query":"select 1","mustBeGreaterThan":0,"mustBeLessThan":10}]}]}
            """);

        foreach (var (source, expected) in new[] { (relationship, customTypeAllowed), (quality, multipleOperatorsAllowed) })
        {
            var args = new List<string> { "contract", "validate", source, "--output-format", "json" };
            if (source == quality) args.Add("--schema");
            if (revision is not null) args.AddRange(["--schema-revision", revision]);
            var result = await CliWorkspace.Run(args.ToArray());
            var report = JObject.Parse(result.Output);

            Assert.That(result.ExitCode, Is.EqualTo(expected ? 0 : 1), result.Output + result.Error);
            Assert.That((string?)report["profile"]!["schemaRevision"], Is.EqualTo(revision ?? "v3.2.0-20261117"));
        }
    }

    [TestCase(CliWorkspace.Odcs, "v3.2.0-20261118", "--schema", "VAL_SCHEMA_REVISION")]
    [TestCase(CliWorkspace.PackageJson, "v3.2.0-20261117", "--schema", "VAL_SCHEMA_REVISION")]
    [TestCase(CliWorkspace.Odcs, "v3.2.0-20261117", "--semantic", "VAL_SCHEMA_REVISION")]
    [TestCase("apiVersion: v3.1.0\nkind: DataContract", "v3.2.0-20261117", "--schema", "VAL_VERSION")]
    public async Task Validate_RejectsInapplicableRevisions(string text, string revision, string layer, string expectedCode)
    {
        using var workspace = new CliWorkspace();
        var path = workspace.Write("contract.yaml", text);
        var result = await CliWorkspace.Run("contract", "validate", path, layer, "--schema-revision", revision, "--output-format", "json");
        var report = JObject.Parse(result.Output);

        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That((string?)report["diagnostics"]![0]!["code"], Is.EqualTo(expectedCode));
        Assert.That((string?)report["layers"]![0]!["state"], Is.EqualTo("Skipped"));
    }

    [Test]
    public async Task Validate_ReportsStructuredDiagnosticsForInvalidPackage()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("invalid.json", "{\"resources\":[]}");
        var result = await CliWorkspace.Run("contract", "validate", source, "--output-format", "json");
        var json = JObject.Parse(result.Output);
        Assert.Multiple(() =>
        {
            Assert.That(result.ExitCode, Is.EqualTo(1));
            Assert.That((bool?)json["valid"], Is.False);
            Assert.That(json["diagnostics"]!.Any(d => (string?)d["sourcePath"] == "$/resources"), Is.True);
            Assert.That((string?)json["diagnostics"]![0]!["severity"], Is.EqualTo("Error"));
        });
    }

    [Test]
    public async Task Validate_RejectsMissingOdcsIdentityAndIncorrectKind()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("invalid.yaml", "kind: Other\nschema: []\n");
        var result = await CliWorkspace.Run("contract", "validate", source, "--output-format", "json");
        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That((string?)JObject.Parse(result.Output)["diagnostics"]![0]!["code"], Is.EqualTo("VAL_VERSION"));
    }

    [Test]
    public async Task Validate_FormatOverrideWorksForExtensionlessDocument()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("descriptor", CliWorkspace.Odcs);
        var result = await CliWorkspace.Run("contract", "validate", source, "--input-format", "odcs");
        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(result.Output, Does.Contain("valid"));
        Assert.That(result.Output.Contains('\u001b'), Is.False);
    }

    [TestCase("", false)]
    [TestCase("--schema", false)]
    [TestCase("--semantic", false)]
    [TestCase("--schema|--semantic", false)]
    [TestCase("--semantic|--schema", false)]
    [TestCase("", true)]
    [TestCase("--schema", true)]
    [TestCase("--semantic", true)]
    [TestCase("--schema|--semantic", true)]
    [TestCase("--semantic|--schema", true)]
    public async Task Validate_AdditiveLayerFlagsSelectExactlyTheRequestedChecks(string flags, bool json)
    {
        using var workspace = new CliWorkspace();
        var text = json ? """{"apiVersion":"v3.2.0","kind":"DataContract","id":"c","version":"1.0.0","status":"draft","schema":[]}""" : CliWorkspace.Odcs;
        var source = workspace.Write("contract.yaml", text);
        var args = new List<string> { "contract", "validate", source, "--output-format", "json" };
        args.AddRange(flags.Split('|', StringSplitOptions.RemoveEmptyEntries));
        var result = await CliWorkspace.Run(args.ToArray());
        var layers = (JArray)JObject.Parse(result.Output)["layers"]!;
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        var expected = flags is "--schema" ? new[] { "Schema" } : flags is "--semantic" ? new[] { "Semantic" } : new[] { "Schema", "Semantic" };
        Assert.That(layers.Select(l => (string?)l["layer"]), Is.EqualTo(expected));
        Assert.That(layers.All(l => (bool?)l["executed"] == true && (string?)l["state"] == "Passed"), Is.True);
    }

    [Test]
    public async Task Validate_SchemaFailureSkipsSemanticAndDoesNotLeakValues()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", CliWorkspace.Odcs + "\ncontractCreatedTs: DO-NOT-EMIT\n");
        var result = await CliWorkspace.Run("contract", "validate", source, "--output-format", "json");
        var report = JObject.Parse(result.Output);
        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That((string?)report["layers"]![0]!["state"], Is.EqualTo("Failed"));
        Assert.That((string?)report["layers"]![1]!["state"], Is.EqualTo("Skipped"));
        Assert.That(result.Output + result.Error, Does.Not.Contain("DO-NOT-EMIT"));
    }

    [Test]
    public async Task Validate_SemanticOnlyPrerequisiteFailureCannotSucceed()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("contract.yaml", "schema: broken\napiVersion: v3.2.0\nkind: DataContract\nid: c\nversion: 1.0.0\nstatus: draft");
        var result = await CliWorkspace.Run("contract", "validate", source, "--semantic", "--output-format", "json");
        var report = JObject.Parse(result.Output);
        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That(report["layers"]!.Count(), Is.EqualTo(1));
        Assert.That((string?)report["layers"]![0]!["layer"], Is.EqualTo("Semantic"));
        Assert.That((string?)report["layers"]![0]!["reason"], Does.Contain("prerequisites"));
        Assert.That(report["diagnostics"]!.Any(d => (string?)d["code"] == "SEM_STRUCTURE"), Is.True);
    }

    [Test]
    public async Task Validate_ZipUsesExistingContainer()
    {
        using var workspace = new CliWorkspace();
        var path = System.IO.Path.Combine(workspace.Path, "package.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("nested/datapackage.json").Open());
            writer.Write(CliWorkspace.PackageJson);
        }
        var result = await CliWorkspace.Run("contract", "validate", path, "--output-format", "json");
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
    }

    [Test]
    public async Task Validate_HttpDescriptor()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            var body = Encoding.UTF8.GetBytes(CliWorkspace.Odcs);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(body);
        });
        var result = await CliWorkspace.Run("contract", "validate", $"http://127.0.0.1:{port}/contract.yaml", "--output-format", "json");
        await serve.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
    }

    [Test]
    public async Task Validate_FailuresHaveStableExitCodesWithoutSourceSnippets()
    {
        using var workspace = new CliWorkspace();
        var source = workspace.Write("broken.json", "{\"password\":\"DO-NOT-EMIT\",broken");
        var invalid = await CliWorkspace.Run("contract", "validate", source, "--output-format", "json");
        var missing = await CliWorkspace.Run("contract", "validate", source + ".missing", "--output-format", "json");
        var invocation = await CliWorkspace.Run("contract", "validate", source, "--output-format", "invalid");
        Assert.Multiple(() =>
        {
            Assert.That(invalid.ExitCode, Is.EqualTo(1));
            Assert.That(invalid.Output + invalid.Error, Does.Not.Contain("DO-NOT-EMIT").And.Not.Contain("Exception"));
            Assert.That(missing.ExitCode, Is.EqualTo(3));
            Assert.That(invocation.ExitCode, Is.EqualTo(2));
            Assert.That(invocation.Error, Is.Not.Empty);
        });
    }
}
