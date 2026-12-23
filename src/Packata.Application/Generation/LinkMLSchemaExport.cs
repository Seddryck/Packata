using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Packata.Core.Contracts;
using Packata.Core;
using Packata.Measurements;
using Packata.LinkML;

namespace Packata.Application.Generation;

internal sealed class LinkMLSchemaExport(List<GenerationDiagnostic> diagnostics, CancellationToken token)
{
    private readonly JsonObject classes = new();
    private readonly JsonObject enums = new();

    internal GenerationResult Export(DataAsset asset, SchemaDocumentOptions? options, bool json)
    {
        token.ThrowIfCancellationRequested();
        var name = options?.Name ?? asset.Name;
        var id = options?.Namespace ?? "urn:packata:local:" + Uri.EscapeDataString(name);
        if (!Uri.TryCreate(id, UriKind.Absolute, out _)) Error(asset.Id, "Schema namespace must be an absolute URI.");
        var root = new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["imports"] = new JsonArray("linkml:types"),
            ["default_range"] = "string",
            ["classes"] = classes,
            ["enums"] = enums,
        };
        var schema = asset.Schema!;
        if (schema.Relationships.Count != 0)
            Warn(asset.Id, "Relational keys and relationships require an explicit LinkML representation.");
        if (!schema.AllowAdditionalProperties || schema.EnforcePropertyOrder)
            Warn(asset.Id, "Canonical property policies are not preserved by this export profile.");
        AddClass(name, asset.Description, schema.Fields, asset.Id);
        ApplyKeys(asset, schema, name);
        if (classes[name] is JsonObject rootClass) ApplySemantics(rootClass, asset.Semantics, "class_uri", asset.Id);
        return Serialize(asset.Id, root, json);
    }

    private GenerationResult Serialize(string assetId, JsonObject root, bool json)
    {
        if (diagnostics.Any(d => d.Severity == "Error")) return new(null, null, null, assetId, null, null, diagnostics);
        var model = new SchemaDefinition(JsonSerializer.SerializeToElement(root));
        var validation = LinkMLValidator.Validate(model);
        diagnostics.AddRange(validation.Diagnostics.Select(d => new GenerationDiagnostic(d.Code,
            d.Severity.ToString(), d.SourcePath, d.Message, "linkml")));
        if (!validation.IsValid) return new(null, null, null, assetId, null, null, diagnostics);

        using var output = new MemoryStream();
        LinkMLSerializer.Serialize(model, output, json ? LinkMLSerializationFormat.Json : LinkMLSerializationFormat.Yaml);
        token.ThrowIfCancellationRequested();
        return new(Encoding.UTF8.GetString(output.ToArray()), json ? "schema.linkml.json" : "schema.linkml.yaml",
            json ? "json" : "yaml", assetId, null, null, diagnostics)
        { MediaType = json ? "application/json" : "application/yaml" };
    }

    private void ApplyKeys(DataAsset asset, DataSchema schema, string name)
    {
        if (classes[name] is JsonObject keyedClass)
        {
            var keys = new JsonObject();
            var sequence = 0;
            foreach (var key in schema.UniqueKeys.Concat(schema.PrimaryKey.Count == 0 ? [] : new[] { schema.PrimaryKey }))
            {
                if (key.Count == 0 || key.Any(k => !IsKeyField(schema, k)))
                {
                    Warn(asset.Id, "Key contains unsupported, nullable or optional fields and was omitted.");
                    continue;
                }
                keys["key_" + ++sequence] = new JsonObject { ["unique_key_slots"] = new JsonArray(key.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()) };
            }
            if (keys.Count > 0) keyedClass["unique_keys"] = keys;
        }
    }

    private static bool IsKeyField(DataSchema schema, string name)
        => schema.Fields.Any(f => f.Name == name && f.Required && !f.Nullable && f.LogicalType is not ("object" or "array" or "map"));

    private void AddClass(string name, string? description, IReadOnlyList<DataField> fields, string path)
    {
        if (classes.ContainsKey(name) || enums.ContainsKey(name))
        {
            Error(path, $"Duplicate generated class or enum name '{name}'.");
            return;
        }
        var attributes = new JsonObject();
        var node = new JsonObject { ["attributes"] = attributes };
        if (description is not null) node["description"] = description;
        classes.Add(name, node);
        foreach (var field in fields)
        {
            var fieldPath = path + "/" + field.Name;
            if (attributes.ContainsKey(field.Name)) { Error(fieldPath, "Duplicate field name."); continue; }
            attributes.Add(field.Name, ProjectField(field, name + "_" + field.Name, fieldPath));
        }
    }

    private JsonObject ProjectField(DataField field, string nestedName, string path)
    {
        token.ThrowIfCancellationRequested();
        var result = new JsonObject { ["required"] = field.Required };
        if (field.Description is not null) result["description"] = field.Description;
        if (field.Nullable || !field.IsNullabilityKnown) Warn(path, "LinkML profile cannot distinguish value nullability.");
        var array = field.LogicalType == "array";
        var value = array ? field.Items : field;
        if (value is null) { Error(path, "Array requires a declared item schema."); return result; }
        if (array) ProjectArray(field, value, result, path);
        var range = ProjectRange(value, result, nestedName, path, array);
        if (value.ValueDomain is { } domain) range = ProjectDomain(domain, nestedName, path, range);
        foreach (var constraint in value.Constraints.Where(c => c.Kind != "enum" || value.ValueDomain is null))
            AddConstraint(result, constraint, path);
        ProjectMeasurement(value, result, path);
        ApplySemantics(result, field.Semantics, "slot_uri", path);
        result["range"] = range;
        return result;
    }

    private void ProjectArray(DataField field, DataField value, JsonObject result, string path)
    {
        result["multivalued"] = true;
        if (value.Nullable || value.LogicalType is "array" or "map") Error(path, "Unsupported nullable or nested collection element.");
        foreach (var constraint in field.Constraints)
            AddConstraint(result, constraint, path);
    }

    private string? ProjectRange(DataField value, JsonObject result, string nestedName, string path, bool array)
    {
        var range = ResolveRange(value, nestedName, path);
        if (value.LogicalType == "object")
        {
            if (value.Children.Count == 0) Error(path, "Opaque object has no declared fields.");
            AddClass(nestedName, value.Description, value.Children, path);
            result["inlined"] = true;
            if (array) result["inlined_as_list"] = true;
        }
        return range;
    }

    private string? ResolveRange(DataField value, string nestedName, string path)
    {
        var resolved = FieldTypeResolver.Resolve(value, new TypeMappingOptions(SourcePath: path));
        diagnostics.AddRange(resolved.Diagnostics.Where(d => d.Target == TypeMappingTarget.Source && d.FieldPath == path)
            .Select(d => new GenerationDiagnostic(d.Code, d.Severity.ToString(), path, d.Message, "linkml")));
        var range = resolved.LogicalType switch
        {
            "string" => "string",
            "integer" => "integer",
            "number" or "decimal" => "decimal",
            "boolean" => "boolean",
            "date" => "date",
            "datetime" or "timestamp" => "datetime",
            "time" => "time",
            "object" => nestedName,
            _ => null,
        };
        if (range is null) Error(path, $"Unsupported logical type '{value.LogicalType}'.");
        return range;
    }

    private string? ProjectDomain(ValueDomain domain, string nestedName, string path, string? range)
    {
        if (domain.AllowedValues is null || domain.AllowedValues.Any(v => v.Kind != ScalarKind.String))
        {
            Error(path, "Only closed string value domains can be represented.");
        }
        else
        {
            range = nestedName + "_enum";
            var entries = EnumEntries(domain);
            if (enums.ContainsKey(range) || classes.ContainsKey(range)) Error(path, $"Duplicate generated enum name '{range}'.");
            else enums.Add(range, new JsonObject { ["permissible_values"] = entries });
        }
        return range;
    }

    private static JsonObject EnumEntries(ValueDomain domain)
    {
        var entries = new JsonObject();
        foreach (var option in domain.AllowedValues!)
        {
            var entry = domain.Entries?.SingleOrDefault(e => e.Value == option);
            var item = new JsonObject();
            if (entry?.Description is { } description) item["description"] = description;
            if (entry?.Label is { } label) item["title"] = label;
            if (entry?.Extensions.TryGetNamespace("linkml", out var extensions) == true && extensions.TryGetValue("meaning", out var meaning) && meaning is string uri) item["meaning"] = uri;
            entries.Add((string)option.Value!, item);
        }
        return entries;
    }

    private void ProjectMeasurement(DataField value, JsonObject result, string path)
    {
        var measurement = value.Measurement;
        var unit = new JsonObject();
        if ((measurement?.Unit ?? value.Unit) is { } ucum)
        {
            try { UcumMeasurementService.Validate(ucum); unit["ucum_code"] = ucum; }
            catch (ArgumentException) { Warn(path, "The unit is not a supported explicit UCUM code."); }
        }
        if (measurement?.UnitReference is { } unitReference) unit["exact_mappings"] = new JsonArray(unitReference);
        if (measurement?.QuantityKind is { } quantityKind) unit["has_quantity_kind"] = quantityKind;
        if (unit.Count > 0) result["unit"] = unit;
    }

    private void ApplySemantics(JsonObject node, SemanticMetadata? semantics, string property, string path)
    {
        if (semantics is null) return;
        string? Uri(SemanticReference reference)
        {
            if (reference.Evidence == SemanticEvidence.Explicit && reference.ExpandedUri is { } expanded) return expanded;
            Warn(path, $"Unresolved or inferred semantic reference '{reference.LexicalUri}' was omitted.");
            return null;
        }
        if (semantics.Concept is { } concept && Uri(concept) is { } uri) node[property] = uri;
        foreach (var group in semantics.Mappings.GroupBy(m => m.Relation))
        {
            if (group.Key == SemanticMappingRelation.Custom) { Warn(path, "Custom semantic mapping predicates are unsupported."); continue; }
            var values = group.Select(m => Uri(m.Target)).Where(u => u is not null).Select(u => (JsonNode?)JsonValue.Create(u)).ToArray();
            if (values.Length > 0) node[group.Key.ToString().ToLowerInvariant() + "_mappings"] = new JsonArray(values);
        }
    }
    private void AddConstraint(JsonObject result, DataConstraint constraint, string path)
    {
        var name = constraint.Kind switch
        {
            "minimum" => "minimum_value",
            "maximum" => "maximum_value",
            "pattern" => "pattern",
            "minItems" => "minimum_cardinality",
            "maxItems" => "maximum_cardinality",
            "uniqueItems" => "list_elements_unique",
            _ => null,
        };
        if (name is null) Warn(path, $"Constraint '{constraint.Kind}' is not representable in this profile.");
        else result[name] = JsonSerializer.SerializeToNode(constraint.Value);
    }

    private void Error(string path, string message) => diagnostics.Add(new("LINKML_EXPORT", "Error", path, message, "linkml"));
    private void Warn(string path, string message) => diagnostics.Add(new("LINKML_EXPORT_LOSS", "Warning", path, message, "linkml"));
}
