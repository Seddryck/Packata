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
            var value = property.GetProperty("value");
            if (bindings.Count > 0 || value.ValueKind != JsonValueKind.Object) throw Invalid(name);
            foreach (var pair in value.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(pair.Name) || pair.Value.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(pair.Value.GetString()) || !bindings.TryAdd(pair.Name, pair.Value.GetString()!))
                    throw Invalid(name);
            }
            if (bindings.Count == 0) throw Invalid(name);
        }
        return bindings;
    }

    private static DataPreviewSelectionException Invalid(string name) =>
        new(DataPreviewSelectionFailure.Binding, $"Declare one Packata '{name}' property with a non-empty mapping of unique names to strings.");
}
