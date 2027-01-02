using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Packata.OpenDataContract.Serialization.Yaml;

/// <summary>Resolves numeric and spatial options from the original YAML structure.</summary>
internal static class PackataPropertyValues
{
    public static void Normalize(DataContract contract, YamlMappingNode? root)
    {
        if (root is null || Get(root, "schema") is not YamlSequenceNode schema) return;
        for (var index = 0; index < contract.Schema.Count; index++)
        {
            if (schema.Children[index] is YamlMappingNode node)
            {
                var dataset = contract.Schema[index];
                if (Get(node, "spatialExtent") is { } extent) dataset.SpatialExtent = Read(extent);
                Fields(dataset.Properties, node);
            }
        }
    }

    private static void Fields(IReadOnlyList<SchemaProperty> fields, YamlMappingNode owner)
    {
        if (Get(owner, "properties") is not YamlSequenceNode sequence) return;
        for (var index = 0; index < fields.Count; index++)
            if (sequence.Children[index] is YamlMappingNode node) Field(fields[index], node);
    }

    private static void Field(SchemaProperty field, YamlMappingNode node)
    {
        PreserveNumericOptions(field, node);
        PreserveSpatialOptions(field, node);
        Fields(field.Properties, node);
        if (field.Items is not null && Get(node, "items") is YamlMappingNode items) Field(field.Items, items);
        if (field.Map is { } map && Get(node, "map") is YamlMappingNode mapNode) MapFields(map, mapNode);
    }

    private const string MultipleOf = "multipleOf";
    private static readonly string[] NumericOptions =
        ["minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", MultipleOf, "precision", "scale"];

    private static void PreserveNumericOptions(SchemaProperty field, YamlMappingNode node)
    {
        if (field.DeclaredLogicalTypeOptions is not { } declared) return;
        var type = (Get(node, "logicalType") as YamlScalarNode)?.Value;
        if (type is not ("integer" or "number" or "decimal")) return;
        if (Get(node, "logicalTypeOptions") is YamlMappingNode options)
            ApplyNumericOptions(field, type, options, new Dictionary<string, object>(declared));
    }

    private static void ApplyNumericOptions(SchemaProperty field, string type, YamlMappingNode options, Dictionary<string, object> values)
    {
        var retained = new Dictionary<string, JsonElement>();
        foreach (var key in NumericOptions)
        {
            if (Get(options, key) is not YamlScalarNode scalar) continue;
            var path = $"{field.Name}.logicalTypeOptions.{key}";
            var value = ReadOption(scalar, type, key, path, retained);
            if (value is not null) values[key] = value;
        }
        field.SetLogicalType(type, values, retained);
    }

    private static object? ReadOption(YamlScalarNode scalar, string type, string key, string path,
        Dictionary<string, JsonElement> retained)
    {
        var token = new Scalar(scalar.Anchor, scalar.Tag, scalar.Value ?? "",
            scalar.Style, true, false, scalar.Start, scalar.End);
        var value = AdapterMapping.MetadataYamlConverter.ReadScalar(token, path);
        if (value is null or bool or string) return null;
        if (FitsOption(type, key, token.Value)) return value;
        var raw = RetainBound(key, token, path);
        retained.Add(key, raw);
        return raw;
    }

    private static bool FitsOption(string type, string key, string text)
    {
        if (key is "precision" or "scale" || (type == "integer" && key != MultipleOf))
            return int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _);
        return Core.Contracts.DescriptorNumbers.TryDecimal(text, out var number) && (key != MultipleOf || number > 0);
    }

    private static JsonElement RetainBound(string key, Scalar token, string path)
    {
        // Only a valid bound can be carried forward. Invalid precision, scale and step declarations still fail.
        if (key is not ("precision" or "scale"))
        {
            try
            {
                var raw = JsonSerializer.Deserialize<JsonElement>(token.Value);
                if (key != MultipleOf || Core.Contracts.DescriptorNumbers.Positive(raw)) return raw;
            }
            catch (JsonException)
            {
                // YAML-only spellings that cannot be represented as raw JSON need an explicit diagnostic.
            }
        }
        throw new YamlException(token.Start, token.End, $"NUM005 at {path}: Cannot represent this numeric option exactly.");
    }

    private static void PreserveSpatialOptions(SchemaProperty field, YamlMappingNode node)
    {
        if (field.LogicalType is Types.UnknownLogicalType { Type: "geometry" or "geography" }
            && Get(node, "logicalTypeOptions") is YamlMappingNode options
            && Read(options) is System.Collections.IDictionary values)
        {
            field.PreserveSpatialOptions(values.Keys.Cast<object>().ToDictionary(
                key => (string)key, key => values[key]!));
        }
    }

    private static void MapFields(MapDefinition map, YamlMappingNode node)
    {
        if (Get(node, "key") is YamlMappingNode key) Field(map.Key, key);
        if (Get(node, "value") is YamlMappingNode value) Field(map.Value, value);
    }

    private static object? Read(YamlNode value)
    {
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(value)).Save(writer, assignAnchors: false);
        return new DeserializerBuilder().WithAttemptingUnquotedStringTypeDeserialization().Build()
            .Deserialize<object>(writer.ToString());
    }

    private static YamlNode? Get(YamlMappingNode node, string name)
        => node.Children.TryGetValue(new YamlScalarNode(name), out var value) ? value : null;
}
