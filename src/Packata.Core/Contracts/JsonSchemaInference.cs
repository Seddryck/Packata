using System.Text.Json;

namespace Packata.Core.Contracts;

/// <summary>Infers dataset fields from the supported subset of JSON Schema Draft 2020-12.</summary>
public static class JsonSchemaInference
{
    private const string Draft = "https://json-schema.org/draft/2020-12/schema";

    public static DataContractInferenceResult Infer(JsonElement document, string assetId = "dataset",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        var diagnostics = new List<ContractInferenceDiagnostic>();
        var reader = new Reader(diagnostics, cancellationToken);
        try
        {
            var asset = reader.Read(document, assetId);
            return new(new DataContract(new(assetId), new(Title: asset.Name, Description: asset.Description),
                [asset], [], new()), diagnostics);
        }
        catch (UnsupportedSchemaException error)
        {
            diagnostics.Add(new("JSI001", InferenceSeverity.Error, error.Path, error.Message));
            return new(null, diagnostics);
        }
    }

    private sealed class Reader(List<ContractInferenceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        public DataAsset Read(JsonElement document, string assetId)
        {
            var schema = ReadKeywords(document, "$", documentRoot: true);
            var (type, nullable) = ReadType(schema, "$");
            if (nullable || type is not ("object" or "array"))
                throw Error("$", "Expected a non-nullable object or array of objects.");

            var title = ReadText(schema, "title", "$");
            var description = ReadText(schema, "description", "$");
            var path = "$";
            if (type == "array")
            {
                ReportRootConstraints(ReadConstraints(schema, type, path), path);
                if (!schema.TryGetValue("items", out var items))
                    throw Error("$/items", "An array dataset requires one object item schema.");
                path = "$/items";
                schema = ReadKeywords(items, path);
                if (ReadType(schema, path) != ("object", false))
                    throw Error(path, "Expected a non-nullable object item schema.");
                title ??= ReadText(schema, "title", path);
                description ??= ReadText(schema, "description", path);
                if (schema.ContainsKey(JsonSchemaExport.UnitAnnotation))
                    Warn(path + "/" + JsonSchemaExport.UnitAnnotation, "Unit annotations apply to fields, so the record-level unit is omitted.");
                Warn("$", "The outer array is treated as a collection of records and is omitted from the inferred record schema.");
            }

            ReportRootConstraints(ReadConstraints(schema, "object", path), path);
            var fields = ReadProperties(schema, path);
            return new(assetId, title ?? assetId, null, description, AssetKind.Table,
                new DataSchema(fields, AllowAdditionalProperties: AllowsAdditionalProperties(schema, path)));
        }

        private DataField ReadField(string name, JsonElement value, string path, bool required)
        {
            var schema = ReadKeywords(value, path);
            var (type, nullable) = ReadType(schema, path);
            var constraints = ReadConstraints(schema, type, path);
            var format = schema.ContainsKey("format") ? ReadText(schema, "format", path) : null;
            var logicalType = format switch
            {
                "date" => "date",
                "date-time" => "datetime",
                "time" => "time",
                _ => type
            };
            if (schema.ContainsKey("title")) Warn(path + "/title", "Field titles are omitted from the inferred schema.");
            if (type == "object" && !AllowsAdditionalProperties(schema, path))
                Warn(path + "/additionalProperties", "The canonical model cannot close a nested object.");

            var annotations = new Dictionary<string, object?>();
            foreach (var key in new[] { "default", "examples" })
            {
                if (!schema.TryGetValue(key, out var annotation)) continue;
                annotations[key] = annotation.Clone();
                ReportNumbers(annotation, PropertyPath(path, key), constraint: false);
            }
            return new(name, logicalType, Format: format, Required: required, Nullable: nullable,
                Extensions: annotations.Count == 0 ? null : ExtensionMetadata.For("jsonSchema", annotations),
                Description: ReadText(schema, "description", path), Constraints: constraints,
                Children: type == "object" ? ReadProperties(schema, path) : [],
                Items: type == "array" && schema.TryGetValue("items", out var item)
                    ? ReadField("item", item, path + "/items", required: false) : null)
            {
                Unit = ReadText(schema, JsonSchemaExport.UnitAnnotation, path)
            };
        }

        private DataField[] ReadProperties(IReadOnlyDictionary<string, JsonElement> schema, string path)
        {
            var required = new HashSet<string>(StringComparer.Ordinal);
            if (schema.TryGetValue("required", out var names))
            {
                if (names.ValueKind != JsonValueKind.Array)
                    throw Error(path + "/required", "Expected an array of unique property names.");
                foreach (var name in names.EnumerateArray())
                {
                    if (name.ValueKind != JsonValueKind.String || !required.Add(name.GetString()!))
                        throw Error(path + "/required", "Expected an array of unique property names.");
                }
            }

            var properties = schema.TryGetValue("properties", out var value)
                ? ReadObject(value, path + "/properties") : [];
            if (!required.IsSubsetOf(properties.Keys))
                throw Error(path + "/required", "Required names must reference declared properties.");

            return properties.Select(property =>
            {
                var fieldPath = PropertyPath(path + "/properties", property.Key);
                if (string.IsNullOrWhiteSpace(property.Key))
                    throw Error(fieldPath, "Packata field names must contain a non-whitespace character.");
                return ReadField(property.Key, property.Value, fieldPath, required.Contains(property.Key));
            }).ToArray();
        }

        private static readonly HashSet<string> StructuralKeywords = new(StringComparer.Ordinal)
        {
            "type", "properties", "items", "required", "additionalProperties", "format",
            "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf",
            "minLength", "maxLength", "pattern", "enum", "minItems", "maxItems", "uniqueItems", "minProperties", "maxProperties"
        };

        private Dictionary<string, JsonElement> ReadKeywords(JsonElement value, string path, bool documentRoot = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var schema = ReadObject(value, path);
            foreach (var (keyword, member) in schema)
            {
                if (StructuralKeywords.Contains(keyword)) continue;
                var keywordPath = PropertyPath(path, keyword);
                if (keyword == "$schema")
                {
                    ValidateDraft(member, keywordPath, documentRoot);
                    continue;
                }
                switch (keyword)
                {
                    case JsonSchemaExport.UnitAnnotation:
                        if (documentRoot) Warn(keywordPath, "Unit annotations apply to fields, so the dataset-level unit is omitted.");
                        _ = ReadText(schema, keyword, path);
                        break;
                    case "title" or "description":
                        _ = ReadText(schema, keyword, path);
                        break;
                    case "examples" or "default" when path != "$":
                        break;
                    case "$id" or "$comment" or "$defs" or "examples" or "default" or "deprecated" or "readOnly" or "writeOnly":
                        Warn(keywordPath, $"The '{keyword}' keyword is omitted from the inferred schema.");
                        break;
                    case "$ref" or "$dynamicRef":
                        throw Error(keywordPath, "References are unsupported. Supply an inline schema.");
                    default:
                        throw Error(keywordPath, $"Unsupported keyword '{keyword}'.");
                }
            }
            return schema;
        }

        private static void ValidateDraft(JsonElement member, string path, bool documentRoot)
        {
            if (!documentRoot || member.ValueKind != JsonValueKind.String || member.GetString() is not (Draft or Draft + "#"))
                throw Error(path, "Only a root JSON Schema Draft 2020-12 declaration is supported.");
        }

        private static Dictionary<string, JsonElement> ReadObject(JsonElement value, string path)
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw Error(path, "Expected a JSON object. Boolean schemas and tuple items are unsupported.");
            var properties = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!properties.TryAdd(property.Name, property.Value))
                    throw Error(PropertyPath(path, property.Name), "Duplicate member.");
            }
            return properties;
        }

        private static (string Type, bool Nullable) ReadType(IReadOnlyDictionary<string, JsonElement> schema, string path)
        {
            if (schema.TryGetValue("type", out var declaration))
            {
                if (declaration.ValueKind == JsonValueKind.String && IsSupportedType(declaration.GetString()))
                    return (declaration.GetString()!, false);
                if (declaration.ValueKind == JsonValueKind.Array)
                {
                    var values = declaration.EnumerateArray().Select(value =>
                        value.ValueKind == JsonValueKind.String ? value.GetString() : null).ToArray();
                    if (values.Length == 1 && IsSupportedType(values[0]))
                        return (values[0]!, false);
                    if (values.Length == 2 && values.Contains("null"))
                    {
                        var nonNull = values[values[0] == "null" ? 1 : 0];
                        if (IsSupportedType(nonNull)) return (nonNull!, true);
                    }
                }
            }
            throw Error(path + "/type", "Declare one supported type (string, boolean, integer, number, object or array), optionally with null.");
        }

        private static bool IsSupportedType(string? type) => type is "string" or "boolean" or "integer" or "number" or "object" or "array";

        private static string? ReadText(IReadOnlyDictionary<string, JsonElement> schema, string keyword, string path)
        {
            if (!schema.TryGetValue(keyword, out var value)) return null;
            if (value.ValueKind != JsonValueKind.String) throw Error(path + "/" + keyword, "Expected a string.");
            return value.GetString();
        }

        private static bool AllowsAdditionalProperties(IReadOnlyDictionary<string, JsonElement> schema, string path)
        {
            if (!schema.TryGetValue("additionalProperties", out var value)) return true;
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw Error(path + "/additionalProperties", "Only a boolean additionalProperties declaration is supported.")
            };
        }

        private List<DataConstraint> ReadConstraints(IReadOnlyDictionary<string, JsonElement> schema, string type, string path)
        {
            var constraints = new List<DataConstraint>();
            foreach (var (keyword, value) in schema)
            {
                switch (keyword)
                {
                    case "properties" or "required" or "additionalProperties" when type != "object":
                    case "items" when type != "array":
                    case "format" when type != "string":
                        throw Error(path + "/" + keyword, $"The '{keyword}' keyword cannot be mapped for '{type}'.");
                    case "format":
                        _ = ReadText(schema, keyword, path);
                        break;
                    case "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "multipleOf":
                    case "minLength" or "maxLength" or "pattern" or "enum":
                    case "minItems" or "maxItems" or "uniqueItems" or "minProperties" or "maxProperties":
                        if (!JsonSchemaExport.IsValidConstraint(keyword, value, type))
                            throw Error(path + "/" + keyword, $"Invalid or unmappable '{keyword}' for '{type}'.");
                        ReportNumbers(value, PropertyPath(path, keyword), constraint: true);
                        constraints.Add(new(keyword, value.Clone()));
                        break;
                }
            }
            return constraints;
        }

        private void ReportNumbers(JsonElement value, string path, bool constraint)
        {
            var retained = new List<MappingDiagnostic>();
            DescriptorNumbers.Report(value, path, retained, constraint);
            foreach (var warning in retained)
                diagnostics.Add(new(warning.Code, InferenceSeverity.Warning, warning.SourcePath, warning.Message));
        }

        private void ReportRootConstraints(IEnumerable<DataConstraint> constraints, string path)
        {
            foreach (var constraint in constraints)
                Warn(path + "/" + constraint.Kind, $"The dataset-level '{constraint.Kind}' constraint is omitted from the inferred record schema.");
        }

        private void Warn(string path, string message) =>
            diagnostics.Add(new("JSI002", InferenceSeverity.Warning, path, $"{path}: {message}"));

        private static UnsupportedSchemaException Error(string path, string message) => new(path, message);

        private static string PropertyPath(string path, string property) =>
            path + "/" + property.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    }

    private sealed class UnsupportedSchemaException(string path, string message) : Exception($"{path}: {message}")
    {
        public string Path { get; } = path;
    }
}
