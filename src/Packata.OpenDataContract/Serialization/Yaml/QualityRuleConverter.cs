using System.Reflection;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace Packata.OpenDataContract.Serialization.Yaml;

/// <summary>Preserves operand presence, including explicit null and explicitly empty ranges.</summary>
internal sealed class QualityRuleConverter : IYamlTypeConverter
{
    public bool Accepts(Type type) => type == typeof(DataQualityRule);
    public object? ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
    {
        var rule = new DataQualityRule();
        parser.Consume<MappingStart>();
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            var key = parser.Consume<Scalar>().Value;
            var property = key == "tags" ? typeof(DataQualityRule).GetProperty(nameof(DataQualityRule.TagEntries))
                : typeof(DataQualityRule).GetProperties().SingleOrDefault(p =>
                p.Name != nameof(DataQualityRule.TagEntries) &&
                p.CanWrite && char.ToLowerInvariant(p.Name[0]) + p.Name[1..] == key);
            if (property is null) { rootDeserializer(typeof(object)); continue; }
            // YAML operands and arguments must retain scalar types, including quoted numeric strings.
            // The default object deserializer otherwise turns unquoted numbers and booleans into strings.
            var value = property.Name.StartsWith("Must", StringComparison.Ordinal) || property.Name == nameof(DataQualityRule.Arguments)
                ? ReadValue(parser, rootDeserializer, $"quality.{key}") : rootDeserializer(property.PropertyType);
            property.SetValue(rule, value);
        }
        return rule;
    }

    private static object? ReadValue(IParser parser, ObjectDeserializer fallback, string path, int depth = 0)
    {
        if (depth > 64) throw new YamlException("Quality values exceed the supported nesting depth.");
        if (parser.TryConsume<Scalar>(out var scalar))
            return EnumerationValueConverter.ReadScalar(scalar, path);
        if (parser.TryConsume<SequenceStart>(out _))
        {
            var values = new List<object?>();
            while (!parser.TryConsume<SequenceEnd>(out _)) values.Add(ReadValue(parser, fallback, $"{path}[{values.Count}]", depth + 1));
            return values;
        }
        if (parser.TryConsume<MappingStart>(out _))
        {
            var values = new Dictionary<string, object?>();
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = parser.Consume<Scalar>().Value;
                values.Add(key, ReadValue(parser, fallback, $"{path}.{key}", depth + 1));
            }
            return values;
        }
        return fallback(typeof(object));
    }

    private static bool ShouldWrite(DataQualityRule rule, string name, bool expectation, object? operand)
        => expectation
            ? rule.DeclaredExpectations.ContainsKey(name) || operand is System.Collections.ICollection { Count: > 0 }
            : operand is not null;

    public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
    {
        var rule = (DataQualityRule)value!;
        emitter.Emit(new MappingStart());
        foreach (var property in typeof(DataQualityRule).GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (property.Name is nameof(DataQualityRule.DeclaredExpectations) or nameof(DataQualityRule.Tags)) continue;
            var operand = property.GetValue(rule);
            var expectation = property.Name.StartsWith("Must", StringComparison.Ordinal);
            if (!ShouldWrite(rule, property.Name, expectation, operand)) continue;
            var key = property.Name == nameof(DataQualityRule.TagEntries) ? "tags" : char.ToLowerInvariant(property.Name[0]) + property.Name[1..];
            emitter.Emit(new Scalar(key));
            if (expectation && Core.Contracts.ScalarValue.TryCreate(operand, out var scalar))
                EnumerationValueConverter.WriteScalar(emitter, scalar, serializer);
            else serializer(operand);
        }
        emitter.Emit(new MappingEnd());
    }
}
