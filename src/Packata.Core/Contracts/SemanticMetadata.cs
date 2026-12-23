using System.Text.Json;

namespace Packata.Core.Contracts;

public enum SemanticEvidence
{
    Explicit,
    Inferred,
}

public enum SemanticMappingRelation
{
    Exact,
    Close,
    Broad,
    Narrow,
    Related,
    Custom,
}

public sealed record SemanticReference(string LexicalUri, string? ExpandedUri = null, string? ModelId = null,
    string? ModelRevision = null, string? SourcePath = null, SemanticEvidence Evidence = SemanticEvidence.Explicit)
{
    public IReadOnlyDictionary<string, string>? NamespaceContext { get; init; }
}

/// <summary>Directed from the owning element concept to the target concept.</summary>
public sealed record SemanticMapping(SemanticMappingRelation Relation, SemanticReference Target, string? PredicateUri = null);

public sealed record SemanticMetadata(SemanticReference? Concept, IReadOnlyList<SemanticMapping> Mappings)
{
    public const string ExtensionProperty = "semanticReferences";
    public IReadOnlyList<SemanticMapping> Mappings { get; init; } = Mappings is null ? [] : Array.AsReadOnly(Mappings.ToArray());

    public static SemanticMetadata? Read(string? value, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (value is null) return null;
        try
        {
            var result = JsonSerializer.Deserialize<SemanticMetadata>(value);
            if (result is null || result.Mappings is null || result.Mappings.Any(mapping => mapping.Target is null ||
                string.IsNullOrWhiteSpace(mapping.Target.LexicalUri) || !Enum.IsDefined(mapping.Relation)) ||
                (result.Concept is not null && string.IsNullOrWhiteSpace(result.Concept.LexicalUri)))
                throw new JsonException("Invalid semantic reference or mapping.");
            return result;
        }
        catch (JsonException exception)
        {
            diagnostics.Add(new("SEMANTIC_REFERENCE", MappingSeverity.Error, path, exception.Message));
            return null;
        }
    }

    public string Encode() => JsonSerializer.Serialize(this);
}
