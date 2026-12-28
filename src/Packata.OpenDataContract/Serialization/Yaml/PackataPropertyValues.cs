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

    private static void PreserveNumericOptions(SchemaProperty field, YamlMappingNode node)
    {
        if (Get(node, "logicalType") is not YamlScalarNode { Value: "integer" or "number" or "decimal" } type
            || Get(node, "logicalTypeOptions") is not YamlMappingNode options
            || field.DeclaredLogicalTypeOptions is not { } declared) return;
        var values = new Dictionary<string, object>(declared);
        foreach (var key in new[] { "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "precision", "scale" })
        {
            if (Get(options, key) is not YamlScalarNode scalar) continue;
            var path = $"{field.Name}.logicalTypeOptions.{key}";
            var token = new YamlDotNet.Core.Events.Scalar(scalar.Anchor, scalar.Tag, scalar.Value ?? "",
                scalar.Style, true, false, scalar.Start, scalar.End);
            var value = AdapterMapping.MetadataYamlConverter.ReadScalar(token, path);
            if (value is bool && key is "exclusiveMinimum" or "exclusiveMaximum") continue;
            if (value is string && !Core.Parsing.ScalarSyntax.IsNumber(scalar.Value)) continue;
            var text = scalar.Value ?? "";
            var integer = key is "precision" or "scale" || (type.Value == "integer" && key != "multipleOf");
            if (integer ? !int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _)
                : !Core.Contracts.DescriptorNumbers.TryDecimal(text, out var number) || (key == "multipleOf" && number <= 0))
                throw new YamlDotNet.Core.YamlException(scalar.Start, scalar.End, $"NUM005 at {path}: Cannot represent this numeric option exactly.");
            values[key] = value!;
        }
        field.SetLogicalType(type.Value, values);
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
