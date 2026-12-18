using System.Text.Json.Nodes;
using NUnit.Framework;
using Packata.Application.Resolution;
using Packata.Application.Validation;
using Packata.Core.Contracts;

namespace Packata.Application.Testing;

public sealed class DefinitionResolutionTests
{
    private static readonly ContractMappingOptions Imports = ContractMappingOptions.Default.WithImports();

    [Test]
    public async Task ResolvesIdsBeforeNamesAndFollowsNestedItemsIntoVersionedJsonAsync()
    {
        using var workspace = new Workspace();
        workspace.Write("terms/leaf.json", """
            {"kind":"SemanticDefinition","version":"2.0.0","logicalType":"string","logicalTypeOptions":{"minLength":6},
             "description":"Inherited description","businessName":"Inherited business name","classification":"public",
             "criticalDataElement":true,"examples":["external"],"customProperties":[{"property":"external","value":"ignore"}],"physicalName":"foreign_column","required":true,"id":"foreign"}
            """);
        workspace.Write("technical/model.yaml", """
            apiVersion: v3.2.0
            kind: DataContract
            id: technical
            version: v1.2.0
            schema:
              - name: token
                properties:
                  - name: list
                    description: Wrong object
              - id: token
                name: target
                properties:
                  - id: list
                    name: renamed
                    items:
                      properties:
                        - id: stable
                          name: renamed_leaf
                          authoritativeDefinitions:
                            - type: semanticDefinition
                              url: ../terms/leaf.json@v2.0.0
            """);
        const string properties = """
            {"id":"local","name":"local","physicalName":"local_column","required":false,"criticalDataElement":false,
             "logicalTypeOptions":{"minLength":0},"examples":[],"customProperties":[{"property":"keep","value":null}],"authoritativeDefinitions":[
              {"type":"semanticDefinition","url":"technical/model.yaml@1.2.0#/schema/token/properties/list/items/properties/stable"},
              {"type":"businessDefinition","url":"https://example.invalid/glossary"}]}
            """;
        var text = Contract(properties);
        var source = workspace.Write("contract.json", text);
        var output = Path.Combine(workspace.Root, "published", "resolved.json");
        var result = await DefinitionResolutionService.ResolveAsync(source, Imports, new(output, Strict: true, SchemaRevision: "v3.2.0-20260908"));
        Assert.That(result.Content, Is.Not.Null, string.Join("; ", result.Diagnostics.Concat(Project(result.Validation))));
        Assert.That(result.Complete, Is.True);
        Assert.That(result.ResolvedReferences, Is.EqualTo(1));
        Assert.That(result.Validation!.SchemaRevision!.Id, Is.EqualTo("v3.2.0-20260908"));
        var property = JsonNode.Parse(result.Content!)!["schema"]![0]!["properties"]![0]!;
        Assert.Multiple(() =>
        {
            Assert.That((string?)property["logicalType"], Is.EqualTo("string"));
            Assert.That((string?)property["description"], Is.EqualTo("Inherited description"));
            Assert.That((string?)property["businessName"], Is.EqualTo("Inherited business name"));
            Assert.That((string?)property["physicalName"], Is.EqualTo("local_column"));
            Assert.That((string?)property["id"], Is.EqualTo("local"));
            Assert.That((int?)property["logicalTypeOptions"]!["minLength"], Is.Zero);
            Assert.That((bool?)property["required"], Is.False);
            Assert.That((bool?)property["criticalDataElement"], Is.False);
            Assert.That(property["examples"]!.AsArray(), Is.Empty);
            var localMetadata = property["customProperties"]!.AsArray().Single()!.AsObject();
            Assert.That((string?)localMetadata["property"], Is.EqualTo("keep"));
            Assert.That(localMetadata.ContainsKey("value"), Is.True);
            Assert.That(localMetadata["value"], Is.Null);
            Assert.That((string?)property["authoritativeDefinitions"]![0]!["url"], Does.StartWith("../technical/model.yaml@1.2.0#"));
            Assert.That((string?)property["authoritativeDefinitions"]![1]!["url"], Is.EqualTo("https://example.invalid/glossary"));
            Assert.That(File.ReadAllText(source), Is.EqualTo(text));
            Assert.That(File.Exists(output), Is.False);
        });
    }

    [Test]
    public async Task RetainsUnresolvedLinksAndStripsOnlyResolvedProvenanceAsync()
    {
        using var workspace = new Workspace();
        workspace.Write("definition.yaml", "description: Resolved");
        var source = workspace.Write("contract.json", Contract("""
            {"name":"ok","authoritativeDefinitions":[{"type":"semanticDefinition","url":"definition.yaml"},{"type":"businessDefinition","url":"literal"}]},
            {"name":"missing","authoritativeDefinitions":[{"type":"semanticDefinition","url":"missing.yaml"}]}
            """));
        var result = await DefinitionResolutionService.ResolveAsync(source, Imports,
            new(Path.Combine(workspace.Root, "away", "resolved.json"), WithoutProvenance: true));
        Assert.That(result.Validation!.Valid, Is.True);
        Assert.That(result.Complete, Is.False);
        Assert.That(result.ResolvedReferences, Is.EqualTo(1));
        Assert.That(result.UnresolvedReferences, Is.EqualTo(1));
        var properties = JsonNode.Parse(result.Content!)!["schema"]![0]!["properties"]!.AsArray();
        Assert.That((string?)properties[0]!["description"], Is.EqualTo("Resolved"));
        Assert.That(properties[0]!["authoritativeDefinitions"]!.AsArray().Count, Is.EqualTo(1));
        Assert.That((string?)properties[0]!["authoritativeDefinitions"]![0]!["url"], Is.EqualTo("literal"));
        Assert.That((string?)properties[1]!["authoritativeDefinitions"]![0]!["url"], Is.EqualTo("../missing.yaml"));
    }

    [TestCase("missing.yaml", "RES_READ")]
    [TestCase("model.yaml#/schema/model/properties/absent", "RES_TARGET")]
    [TestCase("model.yaml#/schema/model/properties/common", "RES_TARGET")]
    [TestCase("model.yaml#/schema/model/properties/abc~3", "RES_LOCATOR")]
    [TestCase("definition.yaml@^1.0.0", "RES_LOCATOR")]
    [TestCase("definition.yaml@1.0.0", "RES_VERSION")]
    [TestCase("numeric.yaml@1", "RES_VERSION")]
    [TestCase("unsupported.yaml", "RES_INCOMPATIBLE")]
    [TestCase("file:///definition.yaml", "RES_UNSUPPORTED")]
    [TestCase("%2F%2Fserver/share/definition.yaml", "RES_UNSUPPORTED")]
    [TestCase("foreign.yaml", "RES_TARGET")]
    [TestCase("model.yaml@1.0.1#/schema/model/properties/absent", "RES_VERSION")]
    [TestCase("https://example.invalid/definition.yaml", "RES_UNSUPPORTED")]
    [TestCase("urn:example:definition@1.0.0", "RES_UNSUPPORTED")]
    [TestCase("loop.yaml", "RES_CYCLE")]
    [TestCase("bad.yaml", "RES_INCOMPATIBLE")]
    [TestCase("bounds.yaml", "RES_INCOMPATIBLE")]
    public async Task ReportsUnresolvedDeclarationsInBothModesAsync(string reference, string code)
    {
        using var workspace = new Workspace();
        workspace.Write("definition.yaml", "description: No version");
        workspace.Write("loop.yaml", "authoritativeDefinitions: [{ type: semanticDefinition, url: ./loop.yaml }]");
        workspace.Write("bad.yaml", "description: 123");
        workspace.Write("bounds.yaml", "logicalType: string\nlogicalTypeOptions: { minLength: 10, maxLength: 2 }");
        workspace.Write("numeric.yaml", "description: Numeric version\nversion: 1");
        workspace.Write("unsupported.yaml", "name: Standalone with no inheritable attributes");
        workspace.Write("foreign.yaml", "name: package\ndescription: Foreign descriptor\nresources: []");
        workspace.Write("model.yaml", Contract("""{"id":"a","name":"common"},{"id":"b","name":"common"}"""));
        var source = workspace.Write("contract.json", Contract($$"""
            {"name":"local","authoritativeDefinitions":[{"type":"semanticDefinition","url":"{{reference}}"}]}
            """));
        var warning = await DefinitionResolutionService.ResolveAsync(source, Imports);
        Assert.That(warning.Content, Is.Not.Null);
        Assert.That(warning.Complete, Is.False);
        Assert.That(warning.Diagnostics.Single(), Matches(code, MappingSeverity.Warning));
        var strict = await DefinitionResolutionService.ResolveAsync(source, Imports, new(Strict: true));
        Assert.That(strict.Content, Is.Null);
        Assert.That(strict.Diagnostics.Single(), Matches(code, MappingSeverity.Error));
    }

    [Test]
    public async Task ResolvesPropertiesByNameWhenNoIdMatchesAsync()
    {
        using var workspace = new Workspace();
        workspace.Write("model.json", Contract("""{"id":"stable","name":"readable","description":"Found by name"}"""));
        var source = workspace.Write("contract.json", Contract("""
            {"name":"local","authoritativeDefinitions":[{"type":"semanticDefinition","url":"model.json#/schema/model/properties/readable"}]}
            """));
        var result = await DefinitionResolutionService.ResolveAsync(source, Imports, new(Strict: true));
        Assert.That(result.Complete, Is.True);
        Assert.That(result.Validation!.OfficialSchemaValid, Is.True);
        Assert.That(result.Validation.Profile!.Uri, Is.EqualTo(DescriptorProfiles.OdcsImportsRfc0032Uri));
        Assert.That(result.Content, Does.Contain("Found by name"));
    }

    [Test]
    public async Task UsesExistingConfigurationForCompositionWithoutImplicitReadsAsync()
    {
        using var workspace = new Workspace();
        workspace.Write("local.yaml", "description: Only explicit resolution inherits this");
        var text = Contract("""
            {"name":"zone","logicalType":"geography","unit":"MW","logicalTypeOptions":{"crs":"OGC:CRS84"},
             "authoritativeDefinitions":[{"type":"semanticDefinition","url":"local.yaml"}]}
            """, """ "slaProperties":[{"property":"latency","value":2,"unit":"hours"}], """);
        var source = workspace.Write("contract.json", text);
        var options = Imports.WithSpatialTypes().WithUcumUnits(sla => sla.AllowLegacyUnits());
        var reverse = ContractMappingOptions.Default.WithUcumUnits(sla => sla.AllowLegacyUnits()).WithSpatialTypes().WithImports().WithImports();
        var declarative = ContractMappingOptions.Default with
        { Odcs = new() { EnableSpatialRfc0048 = true, EnableUcumUnits = true, AllowLegacySlaUnits = true, EnableImportsRfc0032 = true } };
        Assert.That(options, Is.EqualTo(reverse).And.EqualTo(declarative));

        var ordinary = DescriptorValidation.Validate(text, "odcs", DescriptorValidation.DefaultLayers, null, default, options);
        var mapped = (ContractDocument.Parse(text) with { MappingOptions = options }).Map().RequireValue();
        Assert.That(ordinary.Valid, Is.True);
        Assert.That(ordinary.Extensions.Select(extension => extension.Uri), Does.Contain(DescriptorProfiles.OdcsImportsRfc0032Uri));
        Assert.That(mapped.Assets[0].Schema!.Fields[0].Description, Is.Null);
        Assert.That((await DefinitionResolutionService.ResolveAsync(source, ContractMappingOptions.Default)).Diagnostics.Single().Code, Is.EqualTo("RES_DISABLED"));
        var resolved = await DefinitionResolutionService.ResolveAsync(source, options, new(SchemaRevision: "v3.2.0-20261029"));
        Assert.That(resolved.Complete, Is.True);
        Assert.That(resolved.Validation!.Extensions.Count, Is.EqualTo(3));
        Assert.That(resolved.Validation.AllowLegacySlaUnits, Is.True);
        Assert.That(resolved.Content, Does.Contain("Only explicit resolution inherits this"));
    }

    [Test]
    public async Task UserCreatedSymlinksRemainUnsupportedAsync()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("Creating symbolic links on Windows requires additional privileges or developer mode.");
        using var workspace = new Workspace();
        workspace.Write("definitions/term.yaml", "description: Must not be inherited");
        Directory.CreateSymbolicLink(Path.Combine(workspace.Root, "alias"), Path.Combine(workspace.Root, "definitions"));
        var source = workspace.Write("contract.json", Contract("""
            {"name":"local","authoritativeDefinitions":[{"type":"semanticDefinition","url":"alias/term.yaml"}]}
            """));

        var result = await DefinitionResolutionService.ResolveAsync(source, Imports);
        Assert.That(result.Content, Is.Not.Null);
        Assert.That(result.Diagnostics.Single(), Matches("RES_UNSUPPORTED", MappingSeverity.Warning));
        Assert.That(result.Content, Does.Not.Contain("Must not be inherited"));
    }

    [Test]
    public async Task LocalSourceCacheReturnsTheSameSnapshotDuringOneOperationAsync()
    {
        using var workspace = new Workspace();
        var path = workspace.Write("term.yaml", "description: Original");
        var sources = new LocalDefinitionSources(default);
        var first = await sources.ReadAsync(path);
        File.WriteAllText(path, "description: Changed");
        var second = await sources.ReadAsync(Path.GetFullPath(path));
        Assert.That(second, Is.SameAs(first));
        Assert.That(LocalDefinitionSources.Text(second.Syntax.Root, "description"), Is.EqualTo("Original"));
    }

    [TestCase("https://reader@example.invalid", "https://reader@example.invalid", null)]
    [TestCase("https://reader@example.invalid/model.yaml@v1.2.0#/schema/id", "https://reader@example.invalid/model.yaml", "v1.2.0")]
    [TestCase("folder@name/model.yaml", "folder@name/model.yaml", null)]
    public void SeparatesVersionFromLocator(string text, string locator, string? version)
    {
        var reference = DocumentReference.ParseVersioned(text, "draft");
        Assert.That(reference.Original, Is.EqualTo(text));
        Assert.That(reference.Locator, Is.EqualTo(locator));
        Assert.That(reference.Version, Is.EqualTo(version));
    }

    [Test]
    public async Task ResolvesSameDocumentAndPreservesReferenceWhenRelocatedAsync()
    {
        using var workspace = new Workspace();
        var source = workspace.Write("contract.json", Contract("""
            {"id":"target","name":"target","authoritativeDefinitions":[{"type":"semanticDefinition","url":"#/schema/model/properties/stable"}]},
            {"id":"stable","name":"renamed","description":"Local definition"}
            """));
        var result = await DefinitionResolutionService.ResolveAsync(source, Imports,
            new(Path.Combine(workspace.Root, "published", "resolved.json"), Strict: true));
        Assert.That(result.Complete, Is.True);
        Assert.That(result.Content, Does.Contain("Local definition").And.Contain("#/schema/model/properties/stable"));
    }

    [Test]
    public async Task StablePropertyBindingChecksVersionAndRejectsNamesAsync()
    {
        using var workspace = new Workspace();
        var source = workspace.Write("source.json", """
            {"kind":"DataContract","apiVersion":"v3.2.0","version":"v1.2.0","schema":[
                {"id":"measurements","name":"renamed","properties":[
                    {"id":"other","name":"other"},{"id":"activePower","name":"power"}]}]}
            """);
        var referencing = Path.Combine(workspace.Root, "nested", "target.yaml");
        var resolver = new DocumentReferenceResolver(new LocalDefinitionSources(default).ReadAsync);
        var dialect = new OdcsPropertyDialect();
        var (document, property) = await resolver.ResolveAsync(
            "../source.json@1.2.0#/schema/measurements/properties/activePower", referencing, dialect);
        Assert.That(document.Path, Is.EqualTo(source));
        Assert.That(LocalDefinitionSources.Text(property, "name"), Is.EqualTo("power"));
        var (_, sameDocument) = await resolver.ResolveAsync("schema/measurements/properties/activePower", source, dialect);
        Assert.That(sameDocument, Is.SameAs(property));
        var mismatch = await Assert.ThrowsAsync<DefinitionResolutionException>(async () =>
            await resolver.ResolveAsync("../source.json@2.0.0#/schema/measurements/properties/activePower", referencing, dialect));
        Assert.That(mismatch!.Code, Is.EqualTo("RES_VERSION"));
        var absent = await Assert.ThrowsAsync<DefinitionResolutionException>(async () =>
            await resolver.ResolveAsync("#/schema/measurements/properties/power", source, dialect));
        Assert.That(absent!.Code, Is.EqualTo("RES_TARGET"));
    }

    [Test]
    public async Task RejectsAmbiguousAndMultiplePropertySourcesAsync()
    {
        using var workspace = new Workspace();
        var source = workspace.Write("source.json", """
            {"kind":"DataContract","apiVersion":"v3.2.0","version":"1.0.0","schema":[
                {"id":"measurements","properties":[{"id":"power"},{"id":"power"}]}]}
            """);
        var resolver = new DocumentReferenceResolver(new LocalDefinitionSources(default).ReadAsync);
        const string reference = "#/schema/measurements/properties/power";
        var duplicate = await Assert.ThrowsAsync<DefinitionResolutionException>(async () =>
            await OdcsPropertyDialect.BindAsync([reference], source, resolver));
        Assert.That(duplicate!.Code, Is.EqualTo("RES_TARGET"));
        var multiple = await Assert.ThrowsAsync<DefinitionResolutionException>(async () =>
            await OdcsPropertyDialect.BindAsync([reference, reference], source, resolver));
        Assert.That(multiple!.Code, Is.EqualTo("RES_TARGET"));
    }

    [TestCase("model.yaml@latest#/schema/model/properties/a~1b", "latest", "a/b")]
    [TestCase("model.yaml#/schema/model/properties/a~0b", null, "a~b")]
    public void PreservesLegacyFragmentEscapingAndFloatingVersions(string text, string? version, string id)
    {
        var locator = DefinitionLocator.Parse(text);
        Assert.That(locator.Reference.Original, Is.EqualTo(text));
        Assert.That(locator.Version, Is.EqualTo(version));
        Assert.That(locator.Segments[^1], Is.EqualTo(id));
    }

    [Test]
    public async Task IndependentDialectUsesSharedRelativeRetrievalAsync()
    {
        using var workspace = new Workspace();
        var target = workspace.Write("terms/term.yaml", "description: Independent");
        var resolver = new DocumentReferenceResolver(new LocalDefinitionSources(default).ReadAsync);
        var dialect = new IndependentDialect();
        var (document, value) = await resolver.ResolveAsync("../terms/term.yaml!description",
            Path.Combine(workspace.Root, "nested", "model.yaml"), dialect);
        Assert.That(document.Path, Is.EqualTo(Path.GetFullPath(target)));
        Assert.That(value, Is.EqualTo("Independent"));
    }

    private sealed class IndependentDialect : IDocumentReferenceDialect<string?>
    {
        public DocumentReference Parse(string reference)
        {
            var parts = reference.Split('!');
            return new(reference, "independent", parts[0], null, parts[1]);
        }

        public void AssertVersion(DefinitionDocument document, DocumentReference reference) { }

        public string? Select(DefinitionDocument document, DocumentReference reference)
            => LocalDefinitionSources.Text(document.Syntax.Root, reference.Fragment!);
    }

    private static NUnit.Framework.Constraints.IResolveConstraint Matches(string code, MappingSeverity severity)
        => Has.Property(nameof(MappingDiagnostic.Code)).EqualTo(code).And.Property(nameof(MappingDiagnostic.Severity)).EqualTo(severity);

    private static IEnumerable<MappingDiagnostic> Project(DescriptorValidationReport? report)
        => report?.Diagnostics.Select(item => new MappingDiagnostic(item.Code, item.Severity, item.SourcePath, item.Message)) ?? [];

    private static string Contract(string properties, string extra = "") => $$"""
        {"apiVersion":"v3.2.0","kind":"DataContract","id":"source","version":"1.0.0","status":"draft",
         {{extra}}"schema":[{"name":"model","properties":[{{properties}}]}]}
        """;

    private sealed class Workspace : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "packata-resolve-" + Guid.NewGuid());
        internal string Write(string relative, string text)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
