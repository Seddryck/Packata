using System.Text.Json;
using Packata.Core.Contracts;

namespace Packata.Application.Products;

/// <summary>Optional local contract locations and per-port publication routes in Packata ODPS custom properties.</summary>
internal static class ProductBindings
{
    internal static IReadOnlyDictionary<string, string> Read(ExtensionMetadata metadata, string name)
    {
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!metadata.TryGetNamespace("odps", out var odps)
            || odps.GetValueOrDefault("customProperties") is not JsonElement properties) return bindings;
        foreach (var property in properties.EnumerateArray())
        {
            if (!property.TryGetProperty("vendor", out var vendor) || vendor.GetString() != "packata"
                || property.GetProperty("property").GetString() != name) continue;
            if (bindings.Count > 0) throw Invalid(name);
            ReadEntries(property.GetProperty("value"), name, bindings);
        }
        return bindings;
    }

    private static void ReadEntries(JsonElement value, string name, Dictionary<string, string> bindings)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid(name);
        foreach (var pair in value.EnumerateObject())
        {
            var target = pair.Value.ValueKind == JsonValueKind.String ? pair.Value.GetString() : null;
            if (string.IsNullOrWhiteSpace(pair.Name) || string.IsNullOrWhiteSpace(target) || !bindings.TryAdd(pair.Name, target))
                throw Invalid(name);
        }
        if (bindings.Count == 0) throw Invalid(name);
    }

    private static DataPreviewSelectionException Invalid(string name) =>
        new(DataPreviewSelectionFailure.Binding, $"Declare one Packata '{name}' property with a non-empty mapping of unique names to strings.");
}
