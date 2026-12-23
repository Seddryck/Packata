using System.Text.Json.Nodes;
using Json.Schema;
using Packata.Core.Contracts;

namespace Packata.LinkML;

public sealed record LinkMLValidationResult(IReadOnlyList<MappingDiagnostic> Diagnostics)
{
    public bool IsValid => Diagnostics.All(d => d.Severity != MappingSeverity.Error);
    public bool HasUnevaluatedChecks => Diagnostics.Any(d => d.Code == "LINKML_UNEVALUATED");
}

public enum LinkMLValidationMode
{
    Strict,
    Permissive,
}

public static class LinkMLValidator
{
    private static readonly Lazy<JsonSchema> Metamodel = new(() => BuildSchema(false));
    private static readonly Lazy<JsonSchema> PermissiveMetamodel = new(() => BuildSchema(true));

    private static JsonSchema BuildSchema(bool permissive)
    {
        using var stream = typeof(LinkMLValidator).Assembly.GetManifestResourceStream("Packata.LinkML.Schema.meta.schema.json")!;
        var node = (JsonObject)JsonNode.Parse(stream)!;
        // The released artifact is open at its root. The strict profile also checks root extension names.
        node["$id"] = permissive ? "urn:packata:linkml:permissive:1.11.0" : "urn:packata:linkml:strict:1.11.0";
        node["additionalProperties"] = permissive;
        if (permissive) AllowUnknownProperties(node);
        return JsonSchema.FromText(node.ToJsonString());
    }

    private static readonly string[] SingletonLists = ["notes", "comments", "todos", "aliases",
        "exact_mappings", "close_mappings", "broad_mappings", "narrow_mappings", "related_mappings", "imports", "slots", "mixins"];

    private static void Normalize(JsonObject declaration)
    {
        foreach (var name in SingletonLists)
        {
            if (declaration[name] is JsonValue scalar && scalar.TryGetValue<string>(out _))
                declaration[name] = new JsonArray(scalar.DeepClone());
        }

        foreach (var collection in new[] { "classes", "slots", "attributes", "slot_usage", "types", "enums", "permissible_values", "subsets", "unique_keys" })
        {
            if (declaration[collection] is JsonObject definitions)
                foreach (var definition in definitions.Select(p => p.Value).OfType<JsonObject>()) Normalize(definition);
        }
    }
    private static void AllowUnknownProperties(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            if (obj["additionalProperties"] is JsonValue value && value.TryGetValue<bool>(out var allow) && !allow)
                obj["additionalProperties"] = true;
            foreach (var child in obj.Select(p => p.Value).OfType<JsonNode>()) AllowUnknownProperties(child);
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array.OfType<JsonNode>()) AllowUnknownProperties(child);
        }
    }
    public static LinkMLValidationResult Validate(SchemaDefinition schema, LinkMLValidationMode mode = LinkMLValidationMode.Strict)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var findings = new List<MappingDiagnostic>();
        var normalized = (JsonObject)JsonNode.Parse(schema.Document.GetRawText())!;
        Normalize(normalized);
        var document = System.Text.Json.JsonSerializer.SerializeToElement(normalized);
        var result = Metamodel.Value.Evaluate(document,
            new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
        if (!result.IsValid)
        {
            if (mode == LinkMLValidationMode.Permissive)
            {
                var permissive = PermissiveMetamodel.Value.Evaluate(document,
                    new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical });
                if (permissive.IsValid)
                    findings.Add(new("LINKML_UNEVALUATED", MappingSeverity.Warning, "$", "Unknown extension properties were preserved but not evaluated."));
                else Collect(permissive, findings);
            }
            else
            {
                Collect(result, findings);
            }
        }
        findings.Add(new("LINKML_UNEVALUATED", MappingSeverity.Information, "$",
            "The pinned JSON Schema validates declaration structure. Import closure, derivation and business data are outside this validation profile."));
        return new(findings.Distinct().ToArray());
    }

    private static void Collect(EvaluationResults result, ICollection<MappingDiagnostic> findings)
    {
        if (result.IsValid) return;
        if (result.Errors is { Count: > 0 } errors)
        {
            foreach (var error in errors)
                findings.Add(new("LINKML_METAMODEL", MappingSeverity.Error, "$" + result.InstanceLocation, error.Value));
        }
        if (result.Details is { } details)
            foreach (var child in details) Collect(child, findings);
    }
}
