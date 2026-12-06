using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json;
using Json.Schema;
using Packata.OpenDataContract.Mapping;

namespace Packata.Application.Validation;

public sealed record DescriptorProfile(string Uri, string Label, string Format)
{
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? SchemaRevision { get; init; }

    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? Status { get; init; }

    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? Id { get; init; }

    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? UpstreamRevision { get; init; }

    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string? UpstreamUrl { get; init; }
}

/// <summary>Provenance of an official, bundled ODCS schema snapshot.</summary>
public sealed record OdcsSchemaRevision(string Id, string SpecificationVersion, DateOnly SnapshotDate, string SourceUrl,
    string SourceCommit, string Sha256);

/// <summary>Explicit, offline profile selection. Source URIs never trigger downloads.</summary>
public static class DescriptorProfiles
{
    public static string DataPackageUri => Registrations["datapackage"].Profile.Uri;
    public static string CategoryTablesUri => Registrations["category-tables"].Profile.Uri;
    public static string OdcsUri => OdcsSchemaSnapshots[^1].SourceUrl;
    public static string DefaultOdcsSchemaRevision => OdcsSchemaSnapshots[^1].Id;
    public static string OdcsSpatialRfc0048Uri => Registrations["odcs-spatial-rfc0048"].Profile.Uri;

    public static string OdcsUnitsRfc0069Uri => Registrations["odcs-units-rfc0069"].Profile.Uri;

    public static string OdcsImportsRfc0032Uri => Registrations["odcs-imports-rfc0032"].Profile.Uri;

    private sealed record Registration(DescriptorProfile Profile, Lazy<JsonSchema>? Artifact);
    private sealed record Extension(string Id, Func<OdcsMappingOptions, bool> Enabled, Action<JsonObject>? Apply);
    private sealed record RevisionDefinition(OdcsSchemaRevision Revision, string File);
    private sealed record RevisionArtifact(RevisionDefinition Definition, Lazy<string> Text, Lazy<JsonSchema> Official);
    private sealed record Definition(string Id, string Uri, string Label, string Format, string? File, string? Dialect,
        string? Status, string? UpstreamRevision, string? UpstreamUrl);
    private static readonly IReadOnlyDictionary<string, Registration> Registrations = ReadRegistry();

    private static readonly Extension[] OdcsExtensions =
    [
        new("odcs-spatial-rfc0048", options => options.EnableSpatialRfc0048, AddSpatialProfile),
        new("odcs-units-rfc0069", options => options.EnableUcumUnits, AddUnitsProfile),
        new("odcs-sla-semantics-rfc0071", options => options.EnableSlaSemanticsRfc0071, AddSlaSemanticsProfile),
        new("odcs-imports-rfc0032", options => options.EnableImportsRfc0032, Apply: null)
    ];
    private static readonly ConcurrentDictionary<(bool PreviewTags, string Revision, string Extensions), JsonSchema> ExtendedSchemas = new();
    private static readonly IReadOnlyDictionary<string, RevisionArtifact> RevisionArtifacts = ReadRevisions();

    /// <summary>Bundled official snapshots, ordered by snapshot date.</summary>
    /// <value>Each revision includes its immutable source and checksum.</value>
    public static IReadOnlyList<OdcsSchemaRevision> OdcsSchemaSnapshots { get; } = Array.AsReadOnly(RevisionArtifacts.Values
        .Select(item => item.Definition.Revision).OrderBy(item => item.SnapshotDate).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray());

    public static IReadOnlyList<string> OdcsSchemaRevisions { get; }
        = Array.AsReadOnly(OdcsSchemaSnapshots.Select(item => item.Id).ToArray());

    internal static OdcsSchemaRevision? FindRevision(string id) => RevisionArtifacts.GetValueOrDefault(id)?.Definition.Revision;

    internal static JsonSchema OfficialOdcsSchema(OdcsSchemaRevision revision) => RevisionArtifacts[revision.Id].Official.Value;

    internal static DescriptorProfile BaseProfile(DescriptorProfile profile, OdcsSchemaRevision? revision) => revision is null
        ? profile : new(revision.SourceUrl, $"ODCS {revision.Id} official JSON Schema", profile.Format) { SchemaRevision = revision.Id };

    internal static DescriptorProfile? Select(JsonObject root, bool odcs)
    {
        if (odcs) return new(OdcsUri, "ODCS v3.2.0 with Packata key/value tag preview", "odcs");
        var uri = root.ContainsKey("$schema") ? DescriptorValidation.Text(root["$schema"]) : DataPackageUri;
        return Registrations.Values.FirstOrDefault(item => item.Profile.Uri == uri && item.Profile.Format == "datapackage")?.Profile;
    }

    internal static IReadOnlyList<DescriptorProfile> SelectExtensions(OdcsMappingOptions options)
        => Array.AsReadOnly(OdcsExtensions.Where(item => item.Enabled(options)).Select(item => Registrations[item.Id].Profile).ToArray());

    internal static DescriptorProfile EffectiveProfile(DescriptorProfile baseProfile, IReadOnlyList<DescriptorProfile> extensions)
        => extensions.Count switch
        {
            0 => baseProfile,
            1 => extensions[0] with { SchemaRevision = baseProfile.SchemaRevision },
            _ => new(baseProfile.Uri + "#extensions=" + string.Join(",", extensions.Select(item => Uri.EscapeDataString(item.Uri))),
                "Packata ODCS proposal profiles", "odcs") { SchemaRevision = baseProfile.SchemaRevision }
        };

    internal static JsonSchema Schema(DescriptorProfile profile, IReadOnlyList<DescriptorProfile> extensions,
        OdcsSchemaRevision? revision, bool useTagPreview)
    {
        if (revision is null) return Registrations.Values.Single(item => item.Profile == profile).Artifact!.Value;
        var fragments = OdcsExtensions.Where(item => item.Apply is not null && extensions.Contains(Registrations[item.Id].Profile)).ToArray();
        if (!useTagPreview && fragments.Length == 0) return OfficialOdcsSchema(revision);
        var cacheKey = (useTagPreview, revision.Id, string.Join("|", fragments.Select(item => item.Id)));
        return ExtendedSchemas.GetOrAdd(cacheKey, _ =>
        {
            var text = RevisionArtifacts[revision.Id].Text.Value;
            var schema = JsonNode.Parse(text)?.AsObject() ?? throw new InvalidOperationException("The pinned schema must be an object.");
            if (useTagPreview) AddTagPreview(schema);
            foreach (var extension in fragments) extension.Apply!(schema);
            return BuildOdcs(schema.ToJsonString());
        });
    }

    private static JsonSchema BuildOdcs(string text) => JsonSchema.FromText(text, new BuildOptions { SchemaRegistry = new SchemaRegistry(), Dialect = Dialect.Draft201909 });

    private static IReadOnlyDictionary<string, RevisionArtifact> ReadRevisions()
    {
        var definitions = JsonSerializer.Deserialize<RevisionDefinition[]>(ReadResource("odcs-revisions.json"),
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException("The ODCS revision registry is missing.");
        return definitions.ToDictionary(item => item.Revision.Id, item =>
        {
            var text = new Lazy<string>(() => ReadPinnedRevision(item));
            return new RevisionArtifact(item, text, new(() => BuildOdcs(text.Value)));
        }, StringComparer.Ordinal);
    }

    private static string ReadPinnedRevision(RevisionDefinition definition)
    {
        using var resource = OpenResource(definition.File);
        var actual = Convert.ToHexString(SHA256.HashData(resource));
        if (!actual.Equals(definition.Revision.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"ODCS schema revision '{definition.Revision.Id}' failed its checksum verification.");
        resource.Position = 0;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }

    private static IReadOnlyDictionary<string, Registration> ReadRegistry()
    {
        var definitions = JsonSerializer.Deserialize<Definition[]>(ReadResource("profiles.json"), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("The pinned profile registry is missing.");
        return definitions.ToDictionary(item => item.Id, item => new Registration(new(item.Uri, item.Label, item.Format)
            { Id = item.Status is null ? null : item.Id, Status = item.Status, UpstreamRevision = item.UpstreamRevision, UpstreamUrl = item.UpstreamUrl },
            item.File is null ? null : new(() => JsonSchema.FromText(SchemaText(item.File, item.Id), new BuildOptions { Dialect = item.Dialect switch
            {
                "draft7" => Dialect.Draft07,
                "draft2019-09" => Dialect.Draft201909,
                _ => throw new InvalidOperationException("Unsupported pinned schema dialect.")
            } }))));
    }

    private static string SchemaText(string file, string id)
    {
        var text = ReadResource(file);
        if (id == "datapackage")
        {
            // The pinned profile declares an array. Table Schema specifies a single string.
            var package = JsonNode.Parse(text)!.AsObject();
            var properties = RequireNode(package, "properties", "resources", "items", "properties", "schema", "properties");
            properties["fieldsMatch"] = RequireNode(properties, "fieldsMatch", "item").DeepClone();
            return package.ToJsonString();
        }
        return text;
    }

    private static void AddTagPreview(JsonObject schema)
    {
        // Preserve the existing key/value tag preview without modifying the official artifact.
        RequireNode(schema, "$defs", "Tags")["items"] = JsonNode.Parse("""
            {
              "oneOf": [
                { "type": "string" },
                {
                  "type": "object",
                  "minProperties": 1,
                  "maxProperties": 1,
                  "propertyNames": { "minLength": 1 },
                  "additionalProperties": { "type": ["string", "number", "boolean"] }
                }
              ]
            }
            """);
    }

    private static void AddUnitsProfile(JsonObject schema)
    {
        if (RequireNode(schema, "$defs", "SchemaBaseProperty", "properties") is not JsonObject properties)
            throw new SchemaProfileConflictException("RFC-0069 requires schema property assertions in an object.");
        if (properties.ContainsKey("unit"))
            throw new SchemaProfileConflictException("RFC-0069 conflicts with an existing schema property unit assertion.");
        properties.Add("unit", JsonNode.Parse(ReadResource("odcs-units-rfc0069.json")));
    }

    private static void AddSlaSemanticsProfile(JsonObject schema)
    {
        if (RequireNode(schema, "$defs", "ServiceLevelAgreementProperty", "properties") is not JsonObject properties
            || properties.ContainsKey("availabilityElement"))
            throw new SchemaProfileConflictException("RFC-0071 requires an extensible SLA property definition.");
        properties.Add("availabilityElement", JsonNode.Parse("""{"type":"string","minLength":1}"""));
    }

    private static void AddSpatialProfile(JsonObject schema)
    {
        AddSpatialExtentProfile(schema);
        var field = RequireNode(schema, "$defs", "SchemaBaseProperty");
        if (RequireNode(field, "properties", "logicalType", "enum") is not JsonArray types
            || RequireNode(field, "allOf") is not JsonArray rules)
            throw new SchemaProfileConflictException("RFC-0048 requires a logical type enum and property rules.");
        foreach (var type in new[] { "geometry", "geography" })
        {
            if (types.Any(item => DescriptorValidation.Text(item) == type))
                throw new SchemaProfileConflictException($"RFC-0048 conflicts with an existing logical type '{type}'.");
            types.Add(type);
        }
        var spatialRule = JsonNode.Parse("""
            {
              "if": { "required": ["logicalType"], "properties": { "logicalType": { "enum": ["geometry", "geography"] } } },
              "then": { "required": ["logicalTypeOptions"], "properties": { "logicalTypeOptions": {} } }
            }
            """) ?? throw new InvalidOperationException("The spatial rule must be an object.");
        var options = JsonNode.Parse(ReadResource("odcs-spatial-rfc0048-options.json"))!;
        RequireNode(options, "properties", "crs")["pattern"] = SpatialRfc0048Mapper.CrsPattern;
        RequireNode(spatialRule, "then", "properties")["logicalTypeOptions"] = options;
        rules.Add(spatialRule);
        rules.Add(JsonNode.Parse("""
            {
              "if": { "required": ["logicalType"], "properties": { "logicalType": { "const": "geometry" } } },
              "then": {
                "properties": { "logicalTypeOptions": { "properties": { "algorithm": false } } }
              }
            }
            """));
    }

    private static void AddSpatialExtentProfile(JsonObject schema)
    {
        if (RequireNode(schema, "$defs", "SchemaObject", "properties") is not JsonObject properties
            || properties.ContainsKey("spatialExtent"))
            throw new SchemaProfileConflictException("RFC-0048 conflicts with the schema-level spatialExtent assertion.");

        properties.Add("spatialExtent", JsonNode.Parse(ReadResource("odcs-spatial-rfc0048-extent.json")));
    }

    private static JsonNode RequireNode(JsonNode node, params string[] path)
    {
        foreach (var segment in path)
        {
            if (node is not JsonObject obj || obj[segment] is not { } child)
                throw new SchemaProfileConflictException($"The pinned schema is missing '{segment}'.");
            node = child;
        }
        return node;
    }

    private static string ReadResource(string file)
    {
        using var reader = new StreamReader(OpenResource(file));
        return reader.ReadToEnd();
    }

    private static Stream OpenResource(string file)
        => typeof(DescriptorProfiles).Assembly.GetManifestResourceStream($"Packata.Application.Validation.Schemas.{file}")
            ?? throw new InvalidOperationException("The pinned profile resource is missing.");
}

internal sealed class SchemaProfileConflictException(string message) : InvalidOperationException(message);
