using System.Text.Json;
using Packata.Core.Contracts;
using YamlDotNet.Serialization;

namespace Packata.Application;

internal static class InferredDescriptorWriter
{
    private const string JsonSchemaKey = "jsonSchema";
    private const string FormatKey = "format";

    internal static (string Content, IReadOnlyList<string> Warnings) Create(DataAsset asset, string format,
        DirectInferenceBinding? binding = null)
    {
        var warnings = new List<string>();
        var schema = asset.Schema ?? throw new InvalidOperationException("The inferred asset has no schema.");
        foreach (var field in schema.Fields)
        {
            if (!field.Extensions.TryGetNamespace(JsonSchemaKey, out var annotations)) continue;
            foreach (var key in annotations.Keys)
                Warn(warnings, $"{field.Name}.{key}", $"The {format} projection omits this JSON Schema annotation.");
        }
        var content = format switch
        {
            "odcs" => Odcs(asset, schema, warnings, binding),
            "datapackage" => DataPackage(asset, schema, warnings, binding),
            _ => throw new ArgumentException("Unsupported inferred descriptor format.", nameof(format))
        };
        return (content, warnings);
    }

    private static string Odcs(DataAsset asset, DataSchema schema, ICollection<string> warnings, DirectInferenceBinding? binding)
    {
        var properties = schema.Fields.Select(field => OdcsField(field, field.Name, warnings, binding is not null)).ToArray();
        for (var index = 0; index < schema.PrimaryKey.Count; index++)
        {
            var property = properties.Single(item => Equals(item["name"], schema.PrimaryKey[index]));
            property["primaryKey"] = true;
            property["primaryKeyPosition"] = index + 1;
        }
        if (schema.UniqueKeys.Any(k => k.Count > 1)) Warn(warnings, asset.Id, "ODCS draft cannot represent composite unique keys.");
        var dataset = new Dictionary<string, object?>
        {
            ["name"] = asset.Id,
            ["properties"] = properties
        };
        if (asset.Description is not null) dataset["description"] = asset.Description;
        if (asset.Name != asset.Id) dataset["businessName"] = asset.Name;
        dataset["customProperties"] = new List<object>
        {
            new { property = "allowAdditionalProperties", vendor = "packata", value = schema.AllowAdditionalProperties },
            new { property = "enforcePropertyOrder", vendor = "packata", value = false }
        };

        if (asset.Semantics is { } semantics) ((List<object>)dataset["customProperties"]!).Add(new { vendor = "packata", property = SemanticMetadata.ExtensionProperty, value = semantics.Encode() });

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
        if (binding is not null && OdcsServer(binding, dataset) is { } server)
            document["servers"] = new[] { server };
        return new SerializerBuilder().WithQuotingNecessaryStrings().DisableAliases()
            .WithTypeConverter(new OpenDataContract.Serialization.Yaml.EnumerationValueConverter())
            .Build().Serialize(document);
    }

    private static Dictionary<string, object?>? OdcsServer(DirectInferenceBinding binding, Dictionary<string, object?> dataset)
    {
        if (binding.Connection is { } connection)
        {
            dataset["physicalName"] = binding.DatabaseObject;
            dataset["physicalType"] = binding.DatabaseObjectKind == AssetKind.View ? "view" : "table";
            return OdcsDatabaseServer(connection);
        }
        if (binding is { Path: { } path, Format: { } format })
        {
            dataset["physicalType"] = "file";
            return OdcsFileServer(path, format);
        }
        return null;
    }

    private static Dictionary<string, object?> OdcsDatabaseServer(ConnectionLocation connection)
    {
        var server = new Dictionary<string, object?>
        {
            ["server"] = "source",
            ["type"] = "custom",
            ["endpointUrl"] = connection.ConnectionUrl
        };
        if (connection.Database is not null) server["database"] = connection.Database;
        if (connection.Host is not null) server["host"] = connection.Host;
        if (connection.Namespace is not null) server["schema"] = connection.Namespace;
        return server;
    }

    private static Dictionary<string, object?> OdcsFileServer(string path, DataFormat format)
    {
        var server = new Dictionary<string, object?>
        {
            ["server"] = "source",
            ["type"] = "local",
            ["path"] = path,
            [FormatKey] = format.Name
        };
        var dialect = FileDialect(format, odcs: true);
        if (dialect.Count > 0)
        {
            server["customProperties"] = dialect.Select(item => new
            {
                vendor = "packata",
                property = item.Key,
                value = item.Value
            }).ToArray();
        }
        return server;
    }

    private static Dictionary<string, object?> OdcsField(DataField field, string path, ICollection<string> warnings, bool direct)
    {
        var type = OdcsLogicalType(field, path, warnings);
        var result = FieldMetadata(field, "logicalType", type);
        result["required"] = field.Required;
        if (direct && field.PhysicalType is not null) result["physicalType"] = field.PhysicalType;
        if (field.Unit is not null) result["unit"] = field.Unit;
        AddOdcsMetadata(result, field);
        if (field.Nullable) Warn(warnings, path, "ODCS v3.2 omits value nullability and retains the non-null type.");
        AddOdcsConstraints(result, field, type, path, warnings, direct);
        if (field.Children.Count > 0)
            result["properties"] = field.Children.Select(child => OdcsField(child, $"{path}.{child.Name}", warnings, direct)).ToArray();
        if (field.Items is { } item) result["items"] = OdcsField(item, path + "[]", warnings, direct);
        return result;
    }

    private static void AddOdcsMetadata(Dictionary<string, object?> result, DataField field)
    {
        if (field.Measurement is { } measurement)
        {
            result["customProperties"] = Packata.OpenDataContract.Mapping.CanonicalMappingExtensions.ToOdcsMeasurementProperties(measurement)
                .Select(property => (object)new { vendor = property.Vendor, property = property.Property, value = property.Value }).ToList();
        }
        if (field.Semantics is { } semantics)
        {
            if (!result.TryGetValue("customProperties", out var custom)) result["customProperties"] = custom = new List<object>();
            ((List<object>)custom!).Add(new { vendor = "packata", property = SemanticMetadata.ExtensionProperty, value = semantics.Encode() });
        }
    }

    private static string? OdcsLogicalType(DataField field, string path, ICollection<string> warnings)
    {
        var type = field.LogicalType switch { "datetime" => "timestamp", null or "any" => "string", _ => field.LogicalType };
        if (type is not ("date" or "time" or "timestamp")
            || !field.Constraints.Any(constraint => constraint.Kind is "minLength" or "maxLength" or "pattern"))
            return type;
        Warn(warnings, path, "ODCS uses a string with its original format to preserve string constraints.");
        return "string";
    }

    private static void AddOdcsConstraints(Dictionary<string, object?> result, DataField field, string? type, string path,
        ICollection<string> warnings, bool direct)
    {
        var options = new Dictionary<string, object?>();
        var format = OdcsFormat(field.Format, type, direct);
        if (format is not null) options[FormatKey] = format;
        foreach (var constraint in JsonSchemaExport.ExportConstraints(field))
        {
            var value = ConstraintValue(constraint);
            if (constraint.Kind == "enum")
            {
                AddOdcsEnum(result, value, type, path, warnings);
            }
            else if (constraint.Kind == "unique" && value.ValueKind == JsonValueKind.True)
            {
                result["unique"] = true;
            }
            else if (TryOdcsOption(constraint.Kind, value, type, out var option))
            {
                options[constraint.Kind] = option;
                if (ChangesBoundKind(option, value))
                    Warn(warnings, path + "." + constraint.Kind, "NUM004: ODCS stores this exact integral bound as an integer.");
            }
            else
            {
                UnsupportedConstraint("ODCS", constraint.Kind, path, value, warnings);
            }
        }
        if (options.Count > 0) result["logicalTypeOptions"] = options;
    }

    private static bool ChangesBoundKind(object? option, JsonElement value)
        => option is int && value.ValueKind == JsonValueKind.Number && !value.TryGetInt32(out _);

    private static void AddOdcsEnum(Dictionary<string, object?> result, JsonElement value, string? type, string path,
        ICollection<string> warnings)
    {
        if (TryOdcsEnum(value, type, out var entries)) result["enum"] = entries;
        else if (value.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Number))
            throw new InvalidOperationException($"NUM006 at {path}.enum: ODCS cannot preserve all enum members and scalar kinds.");
        else Warn(warnings, path, "ODCS cannot preserve this enum. It requires distinct, non-null scalar values compatible with the field type.");
    }

    private static void UnsupportedConstraint(string target, string kind, string path, JsonElement value, ICollection<string> warnings)
    {
        if (value.ValueKind == JsonValueKind.Number)
            throw new InvalidOperationException($"NUM006 at {path}.{kind}: {target} cannot preserve the numeric constraint exactly.");
        Warn(warnings, path, $"{target} cannot preserve '{kind}' with this value.");
    }

    private static string? OdcsFormat(string? format, string? type, bool direct) =>
        (format, type, direct) switch
        {
            ("fp32", "number", true) => "f32",
            ("fp64", "number", true) => "f64",
            _ => format
        };

    private static bool TryOdcsEnum(JsonElement value, string? type, out List<OpenDataContract.EnumerationValue> entries)
    {
        entries = [];
        var values = new HashSet<ScalarValue>();
        foreach (var item in value.EnumerateArray())
        {
            if (!ScalarValue.TryCreate(item, out var scalar) || scalar.Value is null || !scalar.IsCompatibleWith(type) || !values.Add(scalar))
                return false;
            entries.Add(new() { Value = scalar.Value });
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
                if (type == "integer" && ExactDecimal(value) is decimal bound && bound == decimal.Truncate(bound)
                    && bound is >= int.MinValue and <= int.MaxValue) option = (int)bound;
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

    private static string DataPackage(DataAsset asset, DataSchema schema, ICollection<string> warnings, DirectInferenceBinding? binding)
    {
        var tableSchema = DataPackageTableSchema(asset, schema, warnings, binding is not null);
        var resource = new Dictionary<string, object?>
        {
            ["name"] = asset.Id,
            ["title"] = asset.Name,
            ["type"] = "table",
            ["data"] = Array.Empty<object>(),
            ["schema"] = tableSchema
        };
        if (asset.Semantics is { } semantics) resource["packata:semanticReferences"] = semantics.Encode();
        if (binding is not null) SetDataPackageBinding(resource, binding);
        if (asset.Description is not null) resource["description"] = asset.Description;
        return JsonSerializer.Serialize(new { name = asset.Id, resources = new[] { resource } },
            new JsonSerializerOptions { WriteIndented = true });
    }

    private static Dictionary<string, object?> DataPackageTableSchema(DataAsset asset, DataSchema schema, ICollection<string> warnings, bool direct)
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

        var fields = schema.Fields.Select(field => DataPackageField(field, allRequired, warnings, direct)).ToArray();
        var tableSchema = new Dictionary<string, object?> { ["fieldsMatch"] = fieldsMatch, ["fields"] = fields };
        if (schema.PrimaryKey.Count > 0) tableSchema["primaryKey"] = schema.PrimaryKey;
        if (schema.UniqueKeys.Count > 0) tableSchema["uniqueKeys"] = schema.UniqueKeys;
        return tableSchema;
    }

    private static void SetDataPackageBinding(Dictionary<string, object?> resource, DirectInferenceBinding binding)
    {
        if (binding.Connection is { } connection)
        {
            resource["connection"] = connection.ConnectionUrl;
            resource["dialect"] = new { type = "database", table = binding.DatabaseObject };
        }
        else if (binding is { Path: not null, Format: { } format })
        {
            resource.Remove("data");
            resource["path"] = binding.Path;
            resource[FormatKey] = format.Name;
            if (format.Compression is not null) resource["compression"] = format.Compression;
            var dialect = FileDialect(format, odcs: false);
            if (dialect.Count > 0) resource["dialect"] = dialect;
        }
    }

    private static Dictionary<string, object?> DataPackageField(DataField field, bool allRequired, ICollection<string> warnings, bool direct)
    {
        var type = field.LogicalType switch { "timestamp" => "datetime", null => "any", _ => field.LogicalType };
        var result = FieldMetadata(field, "type", type);
        if (field.Unit is not null) Warn(warnings, field.Name, "Data Package cannot represent the declared unit as field metadata.");
        AddDataPackageMeasurement(result, field.Measurement);
        if (field.Semantics is { } semantics) result["packata:semanticReferences"] = semantics.Encode();
        if (CanWriteDataPackageFormat(field.Format, type, direct)) result[FormatKey] = field.Format;
        if (field.Required && !allRequired)
            Warn(warnings, field.Name, "Data Package field matching cannot preserve individual presence requirements in a mixed schema.");
        var constraints = DataPackageConstraints(field, warnings);
        if (constraints.Count > 0) result["constraints"] = constraints;
        return result;
    }

    private static void AddDataPackageMeasurement(Dictionary<string, object?> result, MeasurementDescriptor? measurement)
    {
        if (measurement is not null)
        {
            if (measurement.Unit is { } unit) result["packata:unit"] = unit;
            if (measurement.UnitReference is { } reference) result["packata:unitReference"] = reference;
            if (measurement.QuantityKind is { } kind) result["packata:quantityKind"] = kind;
        }
    }

    private static bool CanWriteDataPackageFormat(string? format, string type, bool direct) =>
        (format, type, direct) switch
        {
            (null, _, _) => false,
            ("uuid", "string", true) => true,
            (_, "date" or "datetime" or "time", _) => false,
            _ => !direct
        };

    private static Dictionary<string, object?> DataPackageConstraints(DataField field, ICollection<string> warnings)
    {
        var constraints = new Dictionary<string, object?>();
        if (!field.Nullable) constraints["required"] = true;
        if (field.LogicalType is "object" or "array")
        {
            var schema = field.ToJsonSchema();
            schema.Remove("description");
            constraints[JsonSchemaKey] = schema;
            if (field.Children.Count > 0 || field.Items is not null)
                Warn(warnings, field.Name, "Nested structure is stored as a JSON Schema constraint. Packata reloads it as a constraint.");
        }
        foreach (var constraint in JsonSchemaExport.ExportConstraints(field))
        {
            var value = ConstraintValue(constraint);
            if (IsDataPackageConstraint(constraint.Kind, value)) constraints[constraint.Kind] = value;
            else if (!constraints.ContainsKey(JsonSchemaKey))
                UnsupportedConstraint("Data Package", constraint.Kind, field.Name, value, warnings);
        }
        return constraints;
    }

    private static bool IsDataPackageConstraint(string kind, JsonElement value) => kind switch
    {
        "minLength" or "maxLength" => value.TryGetInt32(out _),
        "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" or "pattern" or "enum" or "unique" => true,
        _ => false
    };

    private static JsonElement ConstraintValue(DataConstraint constraint) => constraint.Value is JsonElement value
        ? value : JsonSerializer.SerializeToElement(constraint.Value);

    private static Dictionary<string, object?> FileDialect(DataFormat format, bool odcs)
    {
        var spreadsheet = format.Name is "xls" or "xlsx";
        string[] names = (spreadsheet, odcs) switch
        {
            (true, _) => ["header", "headerRows", "sheetName", "sheetNumber"],
            (false, true) => ["header", "headerRows", "delimiter", "quoteChar", "lineTerminator", "commentRows"],
            _ => ["header", "headerRows", "delimiter", "quoteChar", "lineTerminator", "doubleQuote", "escapeChar",
                "nullSequence", "skipInitialSpace", "commentRows", "commentChar"]
        };
        var dialect = format.Options.Where(item => item.Value is not null && names.Contains(item.Key))
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        if (!odcs && format.Name is "csv" or "tsv" or "psv" or "xls" or "xlsx")
            dialect["type"] = spreadsheet ? "spreadsheet" : "delimited";
        return dialect;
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
