using Packata.Core.Contracts;
using Packata.LinkML;

namespace Packata.Application;

internal static class LinkMLSemantics
{
    internal static SemanticMetadata? Read(EffectiveSlot slot) => Read(slot.Definition, slot.Source, "slot_uri", slot.SourceOf);

    internal static SemanticMetadata? Read(Element element, SchemaDefinition schema, string conceptProperty, Func<string, SchemaDefinition>? sourceOf = null)
    {
        SemanticReference Reference(string lexical, string property)
        {
            var source = sourceOf?.Invoke(property) ?? schema;
            return new(lexical, LinkMLSchemaView.Expand(lexical, source), source.Id, source.Version, element.Path + "/" + property)
            {
                NamespaceContext = source.Prefixes.ToDictionary(p => p.Key, p => p.Value.Reference!, StringComparer.Ordinal),
            };
        }
        var concept = element.Text(conceptProperty) is { } uri ? Reference(uri, conceptProperty) : null;
        var mappings = new List<SemanticMapping>();
        foreach (var (property, relation) in new[]
        {
            ("exact_mappings", SemanticMappingRelation.Exact),
            ("close_mappings", SemanticMappingRelation.Close),
            ("broad_mappings", SemanticMappingRelation.Broad),
            ("narrow_mappings", SemanticMappingRelation.Narrow),
            ("related_mappings", SemanticMappingRelation.Related),
        })
            mappings.AddRange(element.Strings(property).Select(uri => new SemanticMapping(relation, Reference(uri, property))));
        return concept is null && mappings.Count == 0 ? null : new(concept, mappings.AsReadOnly());
    }
}
