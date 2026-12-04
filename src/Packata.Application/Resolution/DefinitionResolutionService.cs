using System.Text;
using System.Text.Json;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Packata.Application.Resolution;

public sealed record DefinitionResolutionOptions(string? OutputPath = null, bool Strict = false,
    bool WithoutProvenance = false, string? SchemaRevision = null);

public sealed record DefinitionResolutionResult(string? Content, DescriptorValidationReport? Validation,
    IReadOnlyList<MappingDiagnostic> Diagnostics, int ResolvedReferences = 0, int UnresolvedReferences = 0)
{
    public bool Complete => Content is not null && UnresolvedReferences == 0;
}

/// <summary>Explicitly materializes local RFC-0032 property definitions in a native ODCS descriptor.</summary>
public static class DefinitionResolutionService
{
    public static async Task<DefinitionResolutionResult> ResolveAsync(string sourcePath, ContractMappingOptions mappingOptions,
        DefinitionResolutionOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mappingOptions);
        cancellationToken.ThrowIfCancellationRequested();
        if (!mappingOptions.Odcs.EnableImportsRfc0032)
            return Failed("RES_DISABLED", "Enable the experimental RFC-0032 imports profile before resolving definitions.");
        if (string.IsNullOrWhiteSpace(sourcePath) || sourcePath.Contains("://", StringComparison.Ordinal))
            return Failed("RES_SOURCE", "Supply the local path of an ODCS YAML or JSON contract.");

        try
        {
            options ??= new();
            var operation = new Operation(Path.GetFullPath(sourcePath), mappingOptions, options, cancellationToken);
            return await operation.RunAsync().ConfigureAwait(false);
        }
        catch (DefinitionResolutionException exception)
        {
            return Failed(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Failed("RES_PATH", "The source or output path is invalid.");
        }
    }

    private static DefinitionResolutionResult Failed(string code, string message)
        => new(null, null, [new(code, MappingSeverity.Error, "$", message)]);

    private sealed class Operation(string sourcePath, ContractMappingOptions mappingOptions, DefinitionResolutionOptions options,
        CancellationToken cancellationToken)
    {
        private const int MaximumLinks = 1024;
        private const int MaximumChainDepth = 32;
        private readonly LocalDefinitionSources sources = new(cancellationToken);
        private readonly List<MappingDiagnostic> diagnostics = [];
        private int resolvedCount;
        private int unresolvedCount;
        private int visitedLinks;

        internal async Task<DefinitionResolutionResult> RunAsync()
        {
            var outputPath = options.OutputPath is null ? sourcePath : Path.GetFullPath(options.OutputPath);
            var relocated = !LocalDefinitionSources.PathComparer.Equals(Path.GetDirectoryName(sourcePath), Path.GetDirectoryName(outputPath));
            var source = await sources.ReadAsync(sourcePath).ConfigureAwait(false);
            if (source.Syntax.Format != "odcs" || LocalDefinitionSources.Text(source.Syntax.Root, "kind") != "DataContract"
                || LocalDefinitionSources.Text(source.Syntax.Root, "apiVersion") != "v3.2.0")
                return Failed("RES_SOURCE", "Resolution requires an ODCS v3.2.0 DataContract.");

            var root = await VisitSectionAsync(source.Syntax.Root, "schema", "$", (asset, path) =>
                VisitSectionAsync(asset, "properties", path, (property, itemPath) =>
                    VisitPropertyAsync(source, property, itemPath, relocated ? outputPath : null))).ConfigureAwait(false);
            var content = Serialize(root, source, outputPath);
            var baseUri = new Uri(Path.GetDirectoryName(outputPath)! + Path.DirectorySeparatorChar);
            var validation = DescriptorValidation.Validate(content, "odcs", DescriptorValidation.DefaultLayers,
                baseUri, cancellationToken, mappingOptions, options.SchemaRevision);
            var canWrite = validation.Valid && (!options.Strict || unresolvedCount == 0);
            return new(canWrite ? content : null, validation, diagnostics.AsReadOnly(), resolvedCount, unresolvedCount);
        }

        private async Task<YamlMappingNode> VisitSectionAsync(YamlMappingNode owner, string key,
            string path, Func<YamlMappingNode, string, Task<YamlMappingNode>> visit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ContractDocument.Child(owner, key) is not YamlSequenceNode children) return owner;
            var result = new YamlSequenceNode { Style = children.Style };
            var changed = false;
            for (var index = 0; index < children.Children.Count; index++)
            {
                var child = children.Children[index];
                var updated = child is YamlMappingNode node ? await visit(node, $"{path}/{key}/{index}").ConfigureAwait(false) : child;
                changed |= !ReferenceEquals(updated, child);
                result.Add(updated);
            }
            return changed ? Replace(owner, key, result) : owner;
        }

        private async Task<YamlMappingNode> VisitPropertyAsync(DefinitionDocument source, YamlMappingNode property, string path,
            string? relocatedOutput)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var updated = await MaterializeAsync(source, property, path, relocatedOutput).ConfigureAwait(false);
            updated = await VisitSectionAsync(updated, "properties", path,
                (child, itemPath) => VisitPropertyAsync(source, child, itemPath, relocatedOutput)).ConfigureAwait(false);
            if (ContractDocument.Child(updated, "items") is not YamlMappingNode items) return updated;
            var mappedItems = await VisitPropertyAsync(source, items, path + "/items", relocatedOutput).ConfigureAwait(false);
            return ReferenceEquals(mappedItems, items) ? updated : Replace(updated, "items", mappedItems);
        }

        private async Task<YamlMappingNode> MaterializeAsync(DefinitionDocument source, YamlMappingNode property, string path,
            string? relocatedOutput)
        {
            if (ContractDocument.Child(property, "authoritativeDefinitions") is not YamlSequenceNode links) return property;
            var targets = TargetLinks(links);
            if (targets.Length == 0) return property;

            var resolved = -1;
            var updated = property;
            if (targets.Length > 1)
            {
                Unresolved(targets.Length, path + "/authoritativeDefinitions", Ambiguous());
            }
            else
            {
                var index = targets[0];
                var linkPath = $"{path}/authoritativeDefinitions/{index}/url";
                try
                {
                    var definition = await FollowAsync(source, (YamlMappingNode)links.Children[index],
                        new(ReferenceEqualityComparer.Instance) { property }).ConfigureAwait(false);
                    updated = DefinitionInheritance.Merge(property, definition, mappingOptions, isProperty: true);
                    resolved = index;
                    resolvedCount++;
                }
                catch (DefinitionResolutionException exception) when (exception.Code != "RES_LIMIT")
                {
                    Unresolved(1, linkPath, exception);
                }
            }

            var rewritten = RewriteLinks(links, targets, resolved, source.Path, relocatedOutput);
            return ReferenceEquals(links, rewritten) ? updated : Replace(updated, "authoritativeDefinitions", rewritten);
        }

        private async Task<YamlMappingNode> FollowAsync(DefinitionDocument from, YamlMappingNode link, HashSet<YamlNode> active)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++visitedLinks > MaximumLinks || active.Count > MaximumChainDepth)
                throw new DefinitionResolutionException("RES_LIMIT", "Resolution exceeds the 1024-link work limit or the maximum chain depth of 32.");
            var locator = DefinitionLocator.Parse(LocalDefinitionSources.Text(link, "url"));
            var source = await sources.ReadAsync(locator.TargetPath(from.Path)).ConfigureAwait(false);
            var definition = DefinitionTargets.Select(source, locator);
            if (!active.Add(definition))
                throw new DefinitionResolutionException("RES_CYCLE", "The definition chain refers back to a property or definition already being resolved.");

            if (ContractDocument.Child(definition, "authoritativeDefinitions") is not YamlSequenceNode links) return definition;
            var targets = TargetLinks(links);
            if (targets.Length > 1) throw Ambiguous();
            if (targets.Length == 0) return definition;
            var nested = await FollowAsync(source, (YamlMappingNode)links.Children[targets[0]], active).ConfigureAwait(false);
            return DefinitionInheritance.Merge(definition, nested, mappingOptions, isProperty: false);
        }

        private YamlSequenceNode RewriteLinks(YamlSequenceNode links, int[] targets, int resolved, string inputPath, string? outputPath)
        {
            var strip = options.WithoutProvenance && resolved >= 0;
            if (!strip && outputPath is null) return links;

            var result = new YamlSequenceNode { Style = links.Style };
            for (var index = 0; index < links.Children.Count; index++)
            {
                if (strip && index == resolved) continue;
                var entry = links.Children[index];
                if (outputPath is not null && Array.IndexOf(targets, index) >= 0 && entry is YamlMappingNode link)
                    entry = Rebase(link, inputPath, outputPath);
                result.Add(entry);
            }
            return result;
        }

        private static YamlMappingNode Rebase(YamlMappingNode link, string inputPath, string outputPath)
        {
            try
            {
                var locator = DefinitionLocator.Parse(LocalDefinitionSources.Text(link, "url"));
                return Replace(link, "url", new YamlScalarNode(locator.Rebase(inputPath, outputPath)) { Style = ScalarStyle.DoubleQuoted });
            }
            catch (DefinitionResolutionException exception) when (exception.Code is "RES_UNSUPPORTED" or "RES_LOCATOR")
            {
                return link;
            }
        }

        private static int[] TargetLinks(YamlSequenceNode links) => links.Children.Select((node, index) => (node, index))
            .Where(item => item.node is YamlMappingNode link && LocalDefinitionSources.Text(link, "type") == DefinitionLocator.LinkType)
            .Select(item => item.index).ToArray();

        private static DefinitionResolutionException Ambiguous()
            => new("RES_AMBIGUOUS", "Declare only one semanticDefinition link per property or definition.");

        private void Unresolved(int count, string path, DefinitionResolutionException exception)
        {
            unresolvedCount += count;
            diagnostics.Add(new(exception.Code, options.Strict ? MappingSeverity.Error : MappingSeverity.Warning, path, exception.Message));
        }

        private static YamlMappingNode Replace(YamlMappingNode node, string key, YamlNode value)
        {
            var copy = new YamlMappingNode(node.Children) { Style = node.Style };
            copy.Children[new YamlScalarNode(key)] = value;
            return copy;
        }

        private string Serialize(YamlMappingNode root, DefinitionDocument source, string outputPath)
        {
            var sourceIsJson = source.Syntax.Text.TrimStart().StartsWith('{');
            var json = options.OutputPath is null ? sourceIsJson : Path.GetExtension(outputPath).Equals(".json", StringComparison.OrdinalIgnoreCase);
            if (ReferenceEquals(root, source.Syntax.Root) && json == sourceIsJson)
                return source.Syntax.Text;

            var nodes = 0;
            var expanded = (YamlMappingNode)Expand(root, ref nodes);
            string content;
            if (json)
            {
                content = DescriptorValidation.ProjectYaml(expanded).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            }
            else
            {
                using var writer = new StringWriter();
                new YamlStream(new YamlDocument(expanded)).Save(writer, assignAnchors: false);
                content = writer.ToString();
            }
            if (Encoding.UTF8.GetByteCount(content) > 4 * 1024 * 1024)
                throw new DefinitionResolutionException("RES_LIMIT", "The materialized descriptor exceeds 4 MiB.");
            return content;
        }

        private YamlNode Expand(YamlNode node, ref int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++count > 100_000)
                throw new DefinitionResolutionException("RES_LIMIT", "The materialized descriptor exceeds the YAML node limit.");
            switch (node)
            {
                case YamlScalarNode scalar:
                    return new YamlScalarNode(scalar.Value) { Style = scalar.Style, Tag = scalar.Tag };
                case YamlMappingNode mapping:
                    var map = new YamlMappingNode { Style = mapping.Style, Tag = mapping.Tag };
                    foreach (var (key, value) in mapping.Children) map.Add(Expand(key, ref count), Expand(value, ref count));
                    return map;
                case YamlSequenceNode sequence:
                    var list = new YamlSequenceNode { Style = sequence.Style, Tag = sequence.Tag };
                    foreach (var child in sequence.Children) list.Add(Expand(child, ref count));
                    return list;
                default:
                    throw new DefinitionResolutionException("RES_PARSE", "The source contains an unsupported YAML node.");
            }
        }
    }
}
