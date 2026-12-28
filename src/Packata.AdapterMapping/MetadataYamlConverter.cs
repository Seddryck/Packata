using System.Globalization;
using System.Text.Json;
using Packata.Core.Contracts;
using Packata.Core.Parsing;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace Packata.AdapterMapping;

/// <summary>Resolve untyped metadata before YAML implicit conversion can round a number.</summary>
internal sealed class MetadataYamlConverter : IYamlTypeConverter
{
    // Selected explicitly on metadata members, never for inline dataset rows.
    public bool Accepts(Type type) => type == typeof(JsonElement);

    public object? ReadYaml(IParser parser, Type type, ObjectDeserializer deserializer)
    {
        var value = Read(parser, deserializer, "value");
        return type == typeof(List<object>) && value is object?[] items ? items.ToList() : value;
    }

    internal static object? Read(IParser parser, ObjectDeserializer deserialize, string path, int depth = 0)
    {
        if (depth > 64) throw new YamlException($"{path}: Metadata nesting exceeds 64 levels.");
        if (parser.TryConsume<SequenceStart>(out _))
        {
            var values = new List<object?>();
            while (!parser.TryConsume<SequenceEnd>(out _))
                values.Add(Read(parser, deserialize, $"{path}[{values.Count}]", depth + 1));
            return values.ToArray();
        }
        if (parser.TryConsume<MappingStart>(out _))
        {
            var map = new Dictionary<string, object?>();
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = parser.Consume<Scalar>().Value;
                map.Add(key, Read(parser, deserialize, $"{path}.{key}", depth + 1));
            }
            return map;
        }
        if (!parser.TryConsume<Scalar>(out var scalar)) return deserialize(typeof(object));
        return ReadScalar(scalar, path);
    }

    internal static object? ReadScalar(Scalar scalar, string path)
    {
        var text = scalar.Value;
        var floating = scalar.Tag == "tag:yaml.org,2002:float";
        var integer = scalar.Tag == "tag:yaml.org,2002:int";
        if (scalar.Tag == "tag:yaml.org,2002:str" || (!floating && !integer && scalar.Style is not (ScalarStyle.Plain or ScalarStyle.Any)))
            return text;
        if (text.ToLowerInvariant() is ".nan" or ".inf" or "+.inf" or "-.inf")
            throw new YamlException(scalar.Start, scalar.End, $"NUM007 at {path}: Nonfinite numbers are unsupported.");
        if (ScalarSyntax.IsNumber(text) && (!integer || ScalarSyntax.IsInteger(text)))
        {
            if (floating && ScalarSyntax.IsInteger(text)) text += ".0";
            try { return DescriptorNumbers.Read(JsonSerializer.Deserialize<JsonElement>(text)); }
            catch (JsonException)
            {
                // YAML also permits leading plus signs, leading zeroes and omitted integral digits.
                if (!floating && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole)) return whole;
                if (!ScalarSyntax.IsInteger(text) && ScalarValue.TryParseNumber(text, out var number)) return number.Value;
            }
        }
        else if (!floating && !integer)
        {
            if (text.ToLowerInvariant() is "null" or "~" or "") return null;
            if (bool.TryParse(text, out var flag)) return flag;
            return text;
        }
        throw new YamlException(scalar.Start, scalar.End, $"NUM005 at {path}: Cannot represent this numeric token exactly.");
    }

    public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
    {
        var element = (JsonElement)value!;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                serializer(element.EnumerateObject().ToDictionary(p => p.Name, p => p.Value));
                break;
            case JsonValueKind.Array:
                serializer(element.EnumerateArray().ToArray());
                break;
            case JsonValueKind.String:
                emitter.Emit(new Scalar(null, null, element.GetString()!, ScalarStyle.DoubleQuoted, true, false));
                break;
            default:
                emitter.Emit(new Scalar(element.GetRawText()));
                break;
        }
    }
}
