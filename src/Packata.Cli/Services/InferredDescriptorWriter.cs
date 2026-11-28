using System.Text.Json;
using Packata.Core.Contracts;
using YamlDotNet.Serialization;

namespace Packata.Cli;

internal static class InferredDescriptorWriter
{
    internal static (string Content, IReadOnlyList<string> Warnings) Create(DataAsset asset, string format)
    {
        var warnings = new List<string>();
        var schema = asset.Schema ?? throw new InvalidOperationException("The inferred asset has no schema.");
        var content = format switch
        {
            "odcs" => Odcs(asset, schema, warnings),
            "datapackage" => DataPackage(asset, schema, warnings),
            _ => throw new ArgumentException("Unsupported inferred descriptor format.", nameof(format))
        };
        return (content, warnings);
    }

    private static string Odcs(DataAsset asset, DataSchema schema, ICollection<string> warnings)
    {
        var dataset = new Dictionary<string, object?>
        {
            ["name"] = asset.Id,
            ["properties"] = schema.Fields.Select(field => OdcsField(field, field.Name, warnings)).ToArray()
        };
        if (asset.Description is not null) dataset["description"] = asset.Description;
        if (asset.Name != asset.Id) dataset["businessName"] = asset.Name;
        dataset["customProperties"] = new[]
        {
            new { property = "allowAdditionalProperties", vendor = "packata", value = schema.AllowAdditionalProperties },
            new { property = "enforcePropertyOrder", vendor = "packata", value = false }
        };

        var document = new Dictionary<string, object?>
        {
            ["apiVersion"] = "v3.2.0",
            ["kind"] = "DataContract",
            ["id"] = asset.Id,
            ["name"] = asset.Name,
            ["version"] = "1.0.0",
            ["status"] = "draft",
            ["schema"] = new[] { dataset }
        };
        return new SerializerBuilder().WithQuotingNecessaryStrings().Build().Serialize(document);
    }

    private static Dictionary<string, object?> OdcsField(DataField field, string path, ICollection<string> warnings)
    {
        var type = field.LogicalType == "datetime" ? "timestamp" : field.LogicalType;
        // ODCS only has string length and pattern options on its string type.
        if (type is "date" or "time" or "timestamp" && field.Constraints.Any(c => c.Kind is "minLength" or "maxLength" or "pattern"))
        {
            Warn(warnings, path, "ODCS uses a string with its original format to preserve string constraints.");
            type = "string";
        }

        var result = FieldMetadata(field, "logicalType", type);
        result["required"] = field.Required;
        if (field.Nullable) Warn(warnings, path, "ODCS v3.2 omits value nullability and retains the non-null type.");
        var options = new Dictionary<string, object?>();
        if (field.Format is not null) options["format"] = field.Format;
        foreach (var constraint in field.Constraints)
        {
            var value = (JsonElement)constraint.Value!;
            if (constraint.Kind == "enum")
            {
                if (TryOdcsEnum(value, type, out var entries)) result["enum"] = entries;
                else Warn(warnings, path, "ODCS cannot preserve this enum. It requires distinct, non-null scalar values compatible with the field type.");
            }
            else if (TryOdcsOption(constraint.Kind, value, type, out var option))
            {
                options[constraint.Kind] = option;
                if (constraint.Kind == "multipleOf")
                    Warn(warnings, path, "ODCS stores 'multipleOf', but Packata's ODCS mapper does not reload it into the canonical field.");
            }
            else
            {
                Warn(warnings, path, $"ODCS cannot preserve '{constraint.Kind}' with this value and logical type.");
            }
        }
        if (options.Count > 0) result["logicalTypeOptions"] = options;
        if (field.Children.Count > 0)
            result["properties"] = field.Children.Select(child => OdcsField(child, $"{path}.{child.Name}", warnings)).ToArray();
        if (field.Items is { } item) result["items"] = OdcsField(item, path + "[]", warnings);
        return result;
    }

    private static bool TryOdcsEnum(JsonElement value, string? type, out List<Dictionary<string, object?>> entries)
    {
        entries = [];
        var values = new HashSet<ScalarValue>();
        foreach (var item in value.EnumerateArray())
        {
            if (!ScalarValue.TryCreate(item, out var scalar) || !scalar.IsCompatibleWith(type) || !values.Add(scalar))
                return false;
            entries.Add(new() { ["value"] = scalar.Value });
        }
        return true;
    }

    private static bool TryOdcsOption(string kind, JsonElement value, string? type, out object? option)
    {
        option = null;
        switch (kind)
        {
            case "minLength" or "maxLength" or "minItems" or "maxItems" or "minProperties" or "maxProperties":
                if (value.TryGetInt32(out var length)) option = length;
                break;
            case "pattern":
                if (!string.IsNullOrWhiteSpace(value.GetString())) option = value.GetString();
                break;
            case "uniqueItems":
                // False is the ODCS default.
                option = value.GetBoolean();
                break;
            case "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum":
                if (type == "integer" && value.TryGetInt32(out var integer)) option = integer;
                if (type == "number") option = ExactDecimal(value);
                break;
            case "multipleOf":
                option = ExactDecimal(value);
                break;
        }
        return option is not null;
    }

    private static object? ExactDecimal(JsonElement value) =>
        ScalarValue.TryParseNumber(value.GetRawText(), out var number) && number.Value is decimal exact ? exact : null;

    private static string DataPackage(DataAsset asset, DataSchema schema, ICollection<string> warnings)
    {
        if (schema.Fields.Count == 0)
            throw new InvalidOperationException("Data Package output requires at least one field.");

        var allRequired = schema.Fields.All(field => field.Required);
        var fieldsMatch = (schema.AllowAdditionalProperties, allRequired) switch
        {
            (true, true) => "subset",
            (false, true) => "equal",
            (false, false) => "superset",
            (true, false) => "partial"
        };
        if (fieldsMatch == "partial" && !schema.Fields.Any(field => field.Required))
            Warn(warnings, asset.Id, "Data Package partial matching requires at least one declared field to be present.");

        var fields = schema.Fields.Select(field => DataPackageField(field, allRequired, warnings)).ToArray();
        var resource = new Dictionary<string, object?>
        {
            ["name"] = asset.Id,
            ["title"] = asset.Name,
            ["type"] = "table",
            ["data"] = Array.Empty<object>(),
            ["schema"] = new { fieldsMatch, fields }
        };
        if (asset.Description is not null) resource["description"] = asset.Description;
        return JsonSerializer.Serialize(new { name = asset.Id, resources = new[] { resource } },
            new JsonSerializerOptions { WriteIndented = true });
    }

    private static Dictionary<string, object?> DataPackageField(DataField field, bool allRequired, ICollection<string> warnings)
    {
        var path = field.Name;
        var result = FieldMetadata(field, "type", field.LogicalType);
        if (field.Format is not null && field.LogicalType is not ("date" or "datetime" or "time"))
            result["format"] = field.Format;
        if (field.Required && !allRequired)
            Warn(warnings, path, "Data Package field matching cannot preserve individual presence requirements in a mixed schema.");
        var constraints = new Dictionary<string, object?>();
        if (!field.Nullable) constraints["required"] = true;
        if (field.LogicalType is "object" or "array")
        {
            var schema = field.ToJsonSchema();
            schema.Remove("description");
            constraints["jsonSchema"] = schema;
            if (field.Children.Count > 0 || field.Items is not null)
                Warn(warnings, path, "Nested structure is stored as a JSON Schema constraint. Packata reloads it as a constraint.");
        }
        foreach (var constraint in field.Constraints)
        {
            var value = (JsonElement)constraint.Value!;
            switch (constraint.Kind)
            {
                case "minLength" or "maxLength" when value.TryGetInt32(out _):
                case "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "pattern" or "enum":
                    constraints[constraint.Kind] = value;
                    break;
                default:
                    if (!constraints.ContainsKey("jsonSchema"))
                        Warn(warnings, path, $"Data Package cannot preserve '{constraint.Kind}' with this value.");
                    break;
            }
        }
        if (constraints.Count > 0) result["constraints"] = constraints;
        return result;
    }

    private static Dictionary<string, object?> FieldMetadata(DataField field, string typeKey, string? type)
    {
        var result = new Dictionary<string, object?> { ["name"] = field.Name, [typeKey] = type };
        if (field.Description is not null) result["description"] = field.Description;
        return result;
    }

    private static void Warn(ICollection<string> warnings, string path, string message) =>
        warnings.Add($"{path}: {message}");
}
