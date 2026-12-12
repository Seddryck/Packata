using System.Collections;
using System.Collections.ObjectModel;
using Packata.Core.Contracts;
using Packata.Core.Execution;

namespace Packata.OpenDataContract.Mapping;

internal static class QualityScopeMapper
{
    internal static IReadOnlyDictionary<string, RuleScope> Map(DataQualityRule native, DataSchema? schema,
        Action<string> invalid)
    {
        var entries = native.CustomProperties.Where(entry => entry is { Vendor: "packata", Property: "scopes" }).ToArray();
        var scopes = new Dictionary<string, RuleScope>(StringComparer.Ordinal);
        if (entries.Length == 0) return new ReadOnlyDictionary<string, RuleScope>(scopes);
        try
        {
            if (entries.Length != 1 || schema is null)
                throw new ArgumentException("Declare Packata scopes once on a table-level quality rule.");
            foreach (var (name, value) in Object(entries[0].ReadMappingValue()))
            {
                var definition = Object(value);
                if (definition.Count != 3 || !definition.TryGetValue("parameters", out var parameters))
                    throw new ArgumentException("A scope requires property, operator and parameters.");
                var op = Text(definition, "operator") switch
                {
                    "equals" => ScopeOperator.Equals,
                    "timestampRange" => ScopeOperator.TimestampRange,
                    _ => throw new ArgumentException("Scope operator must be equals or timestampRange.")
                };
                var roles = Object(parameters);
                var scope = new RuleScope(Text(definition, "property"), op,
                    new ReadOnlyDictionary<string, string>(roles.Keys.ToDictionary(key => key, key => Text(roles, key), StringComparer.Ordinal)));
                scope.Validate(schema);
                scopes.Add(name, scope);
            }
            if (scopes.Count == 0) throw new ArgumentException("Declare at least one named scope.");
        }
        catch (ArgumentException error)
        {
            invalid(error.Message);
            scopes.Clear();
        }
        return new ReadOnlyDictionary<string, RuleScope>(scopes);
    }

    private static Dictionary<string, object?> Object(object? value)
    {
        if (value is not IDictionary map) throw new ArgumentException("Scope declarations and parameters must be mappings.");
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (DictionaryEntry pair in map)
        {
            if (pair.Key is not string key || string.IsNullOrWhiteSpace(key) || !result.TryAdd(key, pair.Value))
                throw new ArgumentException("Scope mapping keys must be distinct non-empty strings.");
        }
        return result;
    }

    private static string Text(Dictionary<string, object?> map, string key)
        => map.TryGetValue(key, out var value) && value is string text && !string.IsNullOrWhiteSpace(text)
            ? text : throw new ArgumentException("Scope properties, operators and parameter names must be non-empty strings.");
}
