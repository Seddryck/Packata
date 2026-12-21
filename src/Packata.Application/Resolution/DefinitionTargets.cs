using Packata.Application.Validation;
using YamlDotNet.RepresentationModel;

namespace Packata.Application.Resolution;

internal static class DefinitionTargets
{
    internal static YamlMappingNode Select(DefinitionDocument document, IReadOnlyList<string> segments)
    {
        var root = document.Syntax.Root;
        return segments.Count == 0 ? SelectStandalone(root) : SelectProperty(root, segments);
    }

    private static YamlMappingNode SelectStandalone(YamlMappingNode root)
    {
        if (ContractDocument.Child(root, "schema") is not null || ContractDocument.Child(root, "definitions") is not null
            || ContractDocument.Child(root, "resources") is not null
            || LocalDefinitionSources.Text(root, "kind") is not (null or "SemanticDefinition"))
            throw TargetError("Use a fragment for an ODCS contract or supply a standalone definition mapping.");
        return root;
    }

    internal static YamlMappingNode SelectProperty(YamlMappingNode root, IReadOnlyList<string> path, bool stableOnly = false)
    {
        if (LocalDefinitionSources.Text(root, "kind") != "DataContract"
            || LocalDefinitionSources.Text(root, "apiVersion") != "v3.2.0")
            throw TargetError("A property fragment requires an ODCS v3.2.0 DataContract source.");

        if (path.Count < 4 || path[0] != "schema" || path[2] != "properties")
            throw TargetError("Use '/schema/<object>/properties/<property>' for an ODCS definition fragment.");
        var property = Named(Named(root, "schema", path[1], stableOnly), "properties", path[3], stableOnly);
        return Descend(property, path, stableOnly);
    }

    private static YamlMappingNode Descend(YamlMappingNode node, IReadOnlyList<string> path, bool stableOnly)
    {
        for (var index = 4; index < path.Count; index++)
        {
            node = path[index] switch
            {
                "properties" when index + 1 < path.Count => Named(node, "properties", path[++index], stableOnly),
                "items" when ContractDocument.Child(node, "items") is YamlMappingNode items => items,
                _ => throw TargetError("The fragment must end at a property and may traverse nested properties or array items.")
            };
        }
        return node;
    }

    internal static void CheckVersion(YamlMappingNode root, string? version)
    {
        if (version is null or "latest") return;
        string? actual = null;
        if (ContractDocument.Child(root, "version") is YamlScalarNode declaration)
        {
            try
            {
                var versionOnly = new YamlMappingNode { { "version", declaration } };
                actual = DescriptorValidation.Text(DescriptorValidation.ProjectYaml(versionOnly)["version"]);
            }
            catch (FormatException) { } // Invalid YAML scalars cannot establish a document version.
        }
        if (string.IsNullOrWhiteSpace(actual))
            throw new DefinitionResolutionException("RES_VERSION", "The definition file lacks a string document version. Declare it to verify the @version assertion.");
        if (!MatchesVersion(actual, version))
            throw new DefinitionResolutionException("RES_VERSION", "The definition file does not match the asserted @version. Update the assertion or use the matching file.");
    }

    internal static bool MatchesVersion(string? actual, string? asserted)
        => asserted is null or "latest" || (actual is not null
            && DefinitionLocator.WithoutPrefix(actual) == DefinitionLocator.WithoutPrefix(asserted));

    private static YamlMappingNode Named(YamlMappingNode parent, string section, string name, bool stableOnly = false)
    {
        var candidates = (ContractDocument.Child(parent, section) as YamlSequenceNode)?.Children.OfType<YamlMappingNode>().ToArray() ?? [];
        var hits = candidates.Where(candidate => LocalDefinitionSources.Text(candidate, "id") == name).Take(2).ToArray();
        if (hits.Length == 0 && !stableOnly)
            hits = candidates.Where(candidate => LocalDefinitionSources.Text(candidate, "name") == name).Take(2).ToArray();
        return hits.Length switch
        {
            1 => hits[0],
            0 => throw TargetError($"No matching id or name was found under '{section}'. Check the fragment."),
            _ => throw TargetError($"The target under '{section}' is ambiguous. Use a unique stable id.")
        };
    }

    private static DefinitionResolutionException TargetError(string message) => new("RES_TARGET", message);
}

internal sealed class SemanticDefinitionDialect : IDocumentReferenceDialect<YamlMappingNode>
{
    internal static SemanticDefinitionDialect Instance { get; } = new();
    public DocumentReference Parse(string reference) => DefinitionLocator.Parse(reference).Reference;
    public void AssertVersion(DefinitionDocument document, DocumentReference reference)
        => DefinitionTargets.CheckVersion(document.Syntax.Root, reference.Version);
    public YamlMappingNode Select(DefinitionDocument document, DocumentReference reference)
        => DefinitionTargets.Select(document, DefinitionLocator.FragmentSegments(reference.Fragment));
}

/// <summary>Stable-ID property references for binding cross-contract transformations.</summary>
internal sealed class OdcsPropertyDialect : IDocumentReferenceDialect<YamlMappingNode>
{
    internal static Task<(DefinitionDocument Document, YamlMappingNode Target)> BindAsync(
        IReadOnlyList<string> transformSourceObjects, string referencingFile, DocumentReferenceResolver resolver)
    {
        if (transformSourceObjects is not [var reference])
            throw new DefinitionResolutionException("RES_TARGET", "Declare exactly one source property reference.");
        return resolver.ResolveAsync(reference, referencingFile, new OdcsPropertyDialect());
    }

    public DocumentReference Parse(string reference)
        {
        var local = reference.StartsWith("schema/", StringComparison.Ordinal) ? "#/" + reference : reference;
        return DefinitionLocator.Parse(local).Reference with { Original = reference, Dialect = "odcs-stable-property" };
    }

    public void AssertVersion(DefinitionDocument document, DocumentReference reference)
        => DefinitionTargets.CheckVersion(document.Syntax.Root, reference.Version);

    public YamlMappingNode Select(DefinitionDocument document, DocumentReference reference)
    {
        if (reference.Fragment is null)
            throw new DefinitionResolutionException("RES_TARGET", "A source property reference requires a property fragment.");
        return DefinitionTargets.SelectProperty(document.Syntax.Root, DefinitionLocator.FragmentSegments(reference.Fragment), stableOnly: true);
    }
}
