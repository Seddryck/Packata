using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.Json;
using Json.Schema;
using Packata.OpenDataContract.Mapping;

namespace Packata.Application.Validation;

public sealed record DescriptorProfile(string Uri, string Label, string Format);

/// <summary>Explicit, offline profile selection. Source URIs never trigger downloads.</summary>
public static class DescriptorProfiles
{
    public static string DataPackageUri => Registrations["datapackage"].Profile.Uri;
    public static string CategoryTablesUri => Registrations["category-tables"].Profile.Uri;
    public static string OdcsUri => Registrations["odcs"].Profile.Uri;
    public static string OdcsSpatialRfc0048Uri => Registrations["odcs-spatial-rfc0048"].Profile.Uri;

    public static string OdcsUnitsRfc0069Uri => Registrations["odcs-units-rfc0069"].Profile.Uri;

    private sealed record Registration(DescriptorProfile Profile, Lazy<JsonSchema> Artifact);
    private sealed record Extension(string Id, Func<OdcsMappingOptions, bool> Enabled, Action<JsonObject> Apply);
    private sealed record Definition(string Id, string Uri, string Label, string Format, string File, string Dialect);
    private static readonly IReadOnlyDictionary<string, Registration> Registrations = ReadRegistry();

    private static readonly Extension[] OdcsExtensions =
    [
        new("odcs-spatial-rfc0048", options => options.EnableSpatialRfc0048, AddSpatialProfile),
        new("odcs-units-rfc0069", options => options.EnableUcumUnits, AddUnitsProfile)
    ];
    private static readonly ConcurrentDictionary<string, JsonSchema> ExtendedSchemas = new(StringComparer.Ordinal);
    private static readonly Lazy<JsonSchema> OfficialOdcs = new(() => BuildOdcs(ReadResource("odcs-v3.2.0.json")));
    internal static JsonSchema OfficialOdcsSchema => OfficialOdcs.Value;

    internal static DescriptorProfile? Select(JsonObject root, bool odcs)
    {
        string? uri = odcs ? OdcsUri : DataPackageUri;
        if (!odcs && root.ContainsKey("$schema")) uri = DescriptorValidation.Text(root["$schema"]);
        return Registrations.Values.FirstOrDefault(item => item.Profile.Uri == uri && (odcs || item.Profile.Format == "datapackage"))?.Profile;
    }

    internal static IReadOnlyList<DescriptorProfile> SelectExtensions(OdcsMappingOptions options)
        => Array.AsReadOnly(OdcsExtensions.Where(item => item.Enabled(options)).Select(item => Registrations[item.Id].Profile).ToArray());

    internal static DescriptorProfile EffectiveProfile(DescriptorProfile baseProfile, IReadOnlyList<DescriptorProfile> extensions)
        => extensions.Count switch
        {
            0 => baseProfile,
            1 => extensions[0],
            _ => new(baseProfile.Uri + "#extensions=" + string.Join(",", extensions.Select(item => Uri.EscapeDataString(item.Uri))),
                "Packata ODCS proposal profiles", "odcs")
        };

    internal static JsonSchema Schema(DescriptorProfile profile, IReadOnlyList<DescriptorProfile> extensions)
    {
        if (extensions.Count == 0) return Registrations.Values.Single(item => item.Profile == profile).Artifact.Value;
        return ExtendedSchemas.GetOrAdd(profile.Uri, _ =>
        {
            var schema = OdcsPreview(ReadResource("odcs-v3.2.0.json"));
            foreach (var extension in OdcsExtensions.Where(item => extensions.Contains(Registrations[item.Id].Profile)))
                extension.Apply(schema);
            return BuildOdcs(schema.ToJsonString());
        });
    }

    private static JsonSchema BuildOdcs(string text) => JsonSchema.FromText(text, new BuildOptions { Dialect = Dialect.Draft201909 });

    private static IReadOnlyDictionary<string, Registration> ReadRegistry()
    {
        var definitions = JsonSerializer.Deserialize<Definition[]>(ReadResource("profiles.json"), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("The pinned profile registry is missing.");
        return definitions.ToDictionary(item => item.Id, item => new Registration(new(item.Uri, item.Label, item.Format),
            new(() => JsonSchema.FromText(SchemaText(item), new BuildOptions { Dialect = item.Dialect switch
            {
                "draft7" => Dialect.Draft07,
                "draft2019-09" => Dialect.Draft201909,
                _ => throw new InvalidOperationException("Unsupported pinned schema dialect.")
            } }))));
    }

    private static string SchemaText(Definition definition)
    {
        var text = ReadResource(definition.File);
        if (definition.Id == "datapackage")
        {
            // The pinned profile declares an array. Table Schema specifies a single string.
            var package = JsonNode.Parse(text)!.AsObject();
            var properties = RequireNode(package, "properties", "resources", "items", "properties", "schema", "properties");
            properties["fieldsMatch"] = RequireNode(properties, "fieldsMatch", "item").DeepClone();
            return package.ToJsonString();
        }
        return definition.Id == "odcs" ? OdcsPreview(text).ToJsonString() : text;
    }

    private static JsonObject OdcsPreview(string text)
    {
        // Preserve the existing key/value tag preview without modifying the official artifact.
        var schema = JsonNode.Parse(text)?.AsObject() ?? throw new InvalidOperationException("The pinned schema must be an object.");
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
        return schema;
    }

    private static void AddUnitsProfile(JsonObject schema)
    {
        var properties = RequireNode(schema, "$defs", "SchemaBaseProperty", "properties").AsObject();
        if (properties.ContainsKey("unit"))
            throw new InvalidOperationException("RFC-0069 conflicts with an existing schema property unit assertion.");
        properties.Add("unit", JsonNode.Parse(ReadResource("odcs-units-rfc0069.json")));
    }

    private static void AddSpatialProfile(JsonObject schema)
    {
        var field = RequireNode(schema, "$defs", "SchemaBaseProperty");
        var types = RequireNode(field, "properties", "logicalType", "enum").AsArray();
        foreach (var type in new[] { "geometry", "geography" })
        {
            if (types.Any(item => DescriptorValidation.Text(item) == type))
                throw new InvalidOperationException($"RFC-0048 conflicts with an existing logical type '{type}'.");
            types.Add(type);
        }
        var rules = RequireNode(field, "allOf").AsArray();
        var encodingRule = JsonNode.Parse("""
            {
              "if": { "required": ["logicalType"], "properties": { "logicalType": { "enum": ["geometry", "geography"] } } },
              "then": { "properties": { "logicalTypeOptions": {} } }
            }
            """) ?? throw new InvalidOperationException("The spatial rule must be an object.");
        RequireNode(encodingRule, "then", "properties")["logicalTypeOptions"] = JsonNode.Parse(ReadResource("odcs-spatial-rfc0048-options.json"));
        rules.Add(encodingRule);
        rules.Add(JsonNode.Parse("""
            {
              "if": { "required": ["logicalType"], "properties": { "logicalType": { "const": "geometry" } } },
              "then": {
                "required": ["logicalTypeOptions"],
                "properties": { "logicalTypeOptions": {
                  "required": ["crs"], "properties": { "algorithm": false }
                } }
              }
            }
            """));
    }

    private static JsonNode RequireNode(JsonNode node, params string[] path)
    {
        foreach (var segment in path)
            node = node[segment] ?? throw new InvalidOperationException($"The pinned schema is missing '{segment}'.");
        return node;
    }

    private static string ReadResource(string file)
    {
        using var stream = typeof(DescriptorProfiles).Assembly.GetManifestResourceStream($"Packata.Application.Validation.Schemas.{file}")
            ?? throw new InvalidOperationException("The pinned profile resource is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
