using System.Text.Json.Nodes;
using Packata.Application.Validation;
using YamlDotNet.RepresentationModel;

namespace Packata.Application.Resolution;

internal static class DefinitionInheritance
{
    private static readonly string[] Attributes =
    [
        "description", "businessName", "logicalType", "logicalTypeOptions", "classification",
        "criticalDataElement", "examples", "enum", "tags", "customProperties", "unit"
    ];
    private static readonly string[] TypeFacets = ["logicalType", "logicalTypeOptions", "enum"];
    private static readonly string[] TypeDependent = ["logicalTypeOptions", "examples", "enum", "unit"];

    internal static YamlMappingNode Merge(YamlMappingNode local, YamlMappingNode definition, ContractMappingOptions options,
        bool isProperty)
    {
        var inherited = MissingAttributes(local, definition);
        if (inherited.Children.Count == 0) return local;

        var localType = LocalDefinitionSources.Text(local, "logicalType");
        CheckCompatibleTypes(localType, LocalDefinitionSources.Text(definition, "logicalType"), inherited);
        var typed = ReadAttributes(inherited, options);
        if (isProperty && localType is null)
            CheckContainerShape(local, DescriptorValidation.Text(typed["logicalType"]));
        if (isProperty || localType is not null || typed.ContainsKey("logicalType")) CheckTypeFacets(local, typed, options);

        var merged = new YamlMappingNode(local.Children) { Style = local.Style };
        foreach (var entry in inherited.Children) merged.Add(entry.Key, entry.Value);
        return merged;
    }

    private static YamlMappingNode MissingAttributes(YamlMappingNode local, YamlMappingNode definition)
    {
        if (!Attributes.Any(name => ContractDocument.Child(definition, name) is not null))
            throw Incompatible("The definition supplies no supported property attributes.");

        var inherited = new YamlMappingNode();
        foreach (var name in Attributes)
        {
            if (!local.Children.ContainsKey(new YamlScalarNode(name)) && ContractDocument.Child(definition, name) is { } declaration)
                inherited.Add(name, declaration);
        }

        return inherited;
    }

    private static void CheckCompatibleTypes(string? localType, string? definitionType, YamlMappingNode inherited)
    {
        if (localType is not null && definitionType is not null && localType != definitionType
            && TypeDependent.Any(name => ContractDocument.Child(inherited, name) is not null))
        {
            throw Incompatible("The definition's type-dependent attributes conflict with the local logical type. Declare the attributes locally or use a compatible definition.");
        }
    }

    private static JsonObject ReadAttributes(YamlMappingNode inherited, ContractMappingOptions options)
    {
        JsonObject typed;
        try { typed = DescriptorValidation.ProjectYaml(inherited); }
        catch (FormatException) { throw Incompatible("The definition uses unsupported scalar values in inheritable attributes."); }

        foreach (var (name, value) in typed)
        {
            if (!ValidAttribute(name, value, options))
                throw Incompatible($"The definition's '{name}' attribute has an unsupported value or requires an enabled profile.");
        }

        return typed;
    }

    private static bool ValidAttribute(string name, JsonNode? value, ContractMappingOptions options) => name switch
    {
        "criticalDataElement" => value is JsonValue boolean && boolean.TryGetValue<bool>(out _),
        "logicalTypeOptions" => value is JsonObject,
        "logicalType" => OdcsSemanticValidation.IsSupportedLogicalType(DescriptorValidation.Text(value), options.Odcs),
        "examples" or "enum" or "tags" or "customProperties" => value is JsonArray,
        "unit" => options.Odcs.EnableUcumUnits && DescriptorValidation.Text(value) is not null,
        _ => DescriptorValidation.Text(value) is not null
    };

    private static void CheckContainerShape(YamlMappingNode local, string? type)
    {
        if ((type == "array" && ContractDocument.Child(local, "items") is null)
            || (type == "map" && ContractDocument.Child(local, "map") is null))
            throw Incompatible("An inherited container type requires its shape to be declared locally.");
    }

    private static void CheckTypeFacets(YamlMappingNode local, JsonObject inherited, ContractMappingOptions options)
    {
        if (!TypeFacets.Any(inherited.ContainsKey)) return;
        var declared = new YamlMappingNode();
        foreach (var name in TypeFacets)
        {
            if (ContractDocument.Child(local, name) is { } value) declared.Add(name, value);
        }
        JsonObject candidate;
        try { candidate = DescriptorValidation.ProjectYaml(declared); }
        catch (FormatException) { return; } // The final descriptor validation reports malformed local values.
        var previous = OdcsSemanticValidation.FirstPropertyTypeIssue(candidate, options.Odcs);
        foreach (var name in TypeFacets)
        {
            if (inherited.TryGetPropertyValue(name, out var value)) candidate[name] = value?.DeepClone();
        }
        var issue = OdcsSemanticValidation.FirstPropertyTypeIssue(candidate, options.Odcs);
        if (issue is not null && issue != previous)
            throw Incompatible("The inherited logical type, options or enumeration is incompatible. " + issue.Message);
    }

    private static DefinitionResolutionException Incompatible(string message) => new("RES_INCOMPATIBLE", message);
}
