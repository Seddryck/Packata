using System.Collections;
using System.Text.Json;
using Packata.Core.Parsing;

namespace Packata.Core.Contracts;

/// <summary>Numeric metadata can be transported even when it cannot be evaluated as a CLR scalar.</summary>
internal static class DescriptorNumbers
{
    public static bool TryDecimal(string text, out decimal value)
    {
        value = default;
        if (!ScalarSyntax.IsNumber(text) || !ScalarValue.TryParseNumber(text, out var scalar)
            || scalar.Value is not decimal number) return false;
        value = number;
        return true;
    }

    internal static object Read(JsonElement number)
    {
        if (number.GetRawText() == "-0") return number.Clone();
        if (!ScalarValue.TryCreate(number, out var scalar)) return number.Clone();
        // Keep the number kind even if serializing the CLR value would emit an integer.
        if (scalar.Kind == ScalarKind.Number && ScalarSyntax.IsInteger(JsonSerializer.Serialize(scalar.Value)))
            return number.Clone();
        return scalar.Value!;
    }

    internal static bool Positive(JsonElement number)
    {
        var text = number.GetRawText().AsSpan();
        var exponent = text.IndexOfAny('e', 'E');
        if (exponent >= 0) text = text[..exponent];
        return text[0] != '-' && text.ContainsAnyInRange('1', '9');
    }

    private static string Index(string path, int index) => path.Contains('/') ? $"{path}/{index}" : $"{path}[{index}]";

    private static string Member(string path, string name) => path.Contains('/')
        ? path + "/" + name.Replace("~", "~0").Replace("/", "~1") : $"{path}.{name}";

    internal static void ReportRetained(JsonElement number, string path, ICollection<MappingDiagnostic> diagnostics, bool constraint)
    {
        var integer = ScalarSyntax.IsInteger(number.GetRawText()) && !number.TryGetInt64(out _);
        diagnostics.Add(new(integer ? "NUM002" : "NUM001", MappingSeverity.Warning, path,
            (integer ? "The integer exceeds the signed 64-bit range." : "The number exceeds the supported precision or range.")
            + " The original numeric token is retained for serialization but cannot be used for scalar validation."));
        if (constraint)
        {
            diagnostics.Add(new("NUM003", MappingSeverity.Warning, path,
                "The complete constraint is retained. Canonical scalar validation cannot evaluate it."));
        }
    }

    internal static IEnumerable<MappingDiagnostic> Unsupported(object? value, string path)
    {
        var diagnostics = new List<MappingDiagnostic>();
        Report(value, path, diagnostics);
        return diagnostics;
    }

    private static void ReportJson(JsonElement element, string path, ICollection<MappingDiagnostic> diagnostics, bool constraint)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    ReportJson(property.Value, Member(path, property.Name), diagnostics, constraint);
                break;
            case JsonValueKind.Array:
                var offset = 0;
                foreach (var item in element.EnumerateArray())
                    ReportJson(item, Index(path, offset++), diagnostics, constraint);
                break;
            case JsonValueKind.Number when !ScalarValue.TryCreate(element, out _):
                ReportRetained(element, path, diagnostics, constraint);
                break;
        }
    }

    public static void Report(object? value, string path, ICollection<MappingDiagnostic> diagnostics, bool constraint = false)
    {
        switch (value)
        {
            case JsonElement element:
                ReportJson(element, path, diagnostics, constraint);
                break;
            case IDictionary map:
                foreach (DictionaryEntry entry in map)
                    Report(entry.Value, Member(path, entry.Key.ToString()!), diagnostics, constraint);
                break;
            case IEnumerable items when value is not string:
                var index = 0;
                foreach (var item in items) Report(item, Index(path, index++), diagnostics, constraint);
                break;
        }
    }
}
