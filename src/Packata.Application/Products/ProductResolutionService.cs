using Packata.Application.Resolution;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.Core.Products;
using YamlDotNet.RepresentationModel;

namespace Packata.Application.Products;

public sealed record ProductPortSelection(PortDirection Direction, string? Id = null, string? Name = null, string? Version = null);
public sealed record ResolvedProductContract(ContractReference Reference, DataContract Contract, Uri BaseUri)
{
    internal ContractDocument? Document { get; init; }
}
public sealed record ResolvedProductPort(DataPort Port, ResolvedProductContract? Contract,
    IReadOnlyList<ResolvedProductContract> Dependencies);
public sealed record ProductResolutionResult(DataProduct? Product, IReadOnlyList<ResolvedProductPort> Ports,
    IReadOnlyList<MappingDiagnostic> Diagnostics)
{
    public bool Complete => Product is not null && Diagnostics.All(item => item.Severity != MappingSeverity.Error);
}

/// <summary>Explicitly supplied trusted source retrieval. The default resolver reads local files only.</summary>
public delegate Task<string> TrustedProductContractSource(Uri uri, CancellationToken cancellationToken);

public static class ProductResolutionService
{
    /// <summary>Associates a contract ID (or ID@version) with a path relative to the product document or a trusted URI.</summary>
    public static async Task<ProductResolutionResult> ResolveAsync(string productPath,
        IReadOnlyDictionary<string, string> locations, TrustedProductContractSource? trustedSource = null,
        ProductPortSelection? selection = null, CancellationToken cancellationToken = default)
        => await new Operation(Path.GetFullPath(productPath), locations, trustedSource, selection, cancellationToken)
            .RunAsync().ConfigureAwait(false);

    internal static Task<ProductResolutionResult> ResolveOutputAsync(string productPath,
        IReadOnlyDictionary<string, string> locations, string portId, ContractMappingOptions outputOptions,
        bool remote, CancellationToken cancellationToken)
        => new Operation(Path.GetFullPath(productPath), locations, null, new(PortDirection.Output, Id: portId),
            cancellationToken, outputOptions, remote).RunAsync();

    private sealed class Operation(string path, IReadOnlyDictionary<string, string> locations,
        TrustedProductContractSource? trustedSource, ProductPortSelection? selection, CancellationToken cancellationToken,
        ContractMappingOptions? outputOptions = null, bool remote = false)
    {
        private readonly LocalDefinitionSources sources = new(cancellationToken);
        private readonly List<MappingDiagnostic> diagnostics = [];
        private readonly Dictionary<string, DefinitionDocument> remoteDocuments = new(StringComparer.Ordinal);
        private IReadOnlyDictionary<string, string> declaredLocations = new Dictionary<string, string>();
        private long remoteBytes;

        internal async Task<ProductResolutionResult> RunAsync()
        {
            ProductInspection inspection;
            try
            {
                var source = await sources.ReadAsync(path).ConfigureAwait(false);
                inspection = ProductDocumentService.Inspect(source.Syntax.Text, cancellationToken);
            }
            catch (DefinitionResolutionException exception)
            {
                return new(null, [], [new(exception.Code, MappingSeverity.Error, "$", exception.Message)]);
            }

            diagnostics.AddRange(inspection.Diagnostics);
            if (!inspection.Valid) return new(inspection.Product, [], diagnostics);

            var product = inspection.Product!;
            var (selected, error) = SelectPorts(product, selection);
            if (error is not null && outputOptions is not null)
                error = "Select an output port by its stable ID. Input ports cannot be published or previewed.";
            if (error is not null)
                return new(product, [], [new("ODPS_PORT_SELECTION", MappingSeverity.Error, "$", error)]);

            try { declaredLocations = ProductBindings.Read(product.Extensions, "contractLocations"); }
            catch (DataPreviewSelectionException exception)
            {
                return new(product, [], [new("ODPS_CONTRACT_LOCATION", MappingSeverity.Error, "$/customProperties", exception.Message)]);
            }
            var resolver = new DocumentReferenceResolver(RetrieveAsync, Locate);
            var results = await ResolvePortsAsync(product, selected, resolver).ConfigureAwait(false);
            return new(product, results, diagnostics);
        }

        private static (IReadOnlyList<DataPort> Ports, string? Error) SelectPorts(DataProduct product, ProductPortSelection? selection)
        {
            if (selection is null) return (product.Ports, null);
            var hasId = !string.IsNullOrWhiteSpace(selection.Id);
            var hasName = !string.IsNullOrWhiteSpace(selection.Name);
            if (hasId == hasName)
                return ([], "Select a port by ID or name, with its direction.");

            var selected = product.Ports.Where(port => port.Direction == selection.Direction &&
                (hasId ? port.Id == selection.Id : port.Name == selection.Name) &&
                (selection.Version is null || port.Version == selection.Version)).ToArray();
            return selected.Length switch
            {
                1 => (selected, null),
                0 => ([], "The selected port was not found."),
                _ => ([], "The port selection is ambiguous; use a stable port ID or name and version.")
            };
        }

        private async Task<IReadOnlyList<ResolvedProductPort>> ResolvePortsAsync(DataProduct product,
            IReadOnlyList<DataPort> selected, DocumentReferenceResolver resolver)
        {
            var results = new List<ResolvedProductPort>();
            var indices = new Dictionary<PortDirection, int>();
            foreach (var port in product.Ports)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var index = indices.GetValueOrDefault(port.Direction);
                indices[port.Direction] = index + 1;
                if (!selected.Contains(port)) continue;
                var portPath = $"$/{(port.Direction == PortDirection.Input ? "inputPorts" : "outputPorts")}/{index}";
                results.Add(await ResolvePortAsync(port, portPath, resolver).ConfigureAwait(false));
            }
            return results;
        }

        private async Task<ResolvedProductPort> ResolvePortAsync(DataPort port, string portPath, DocumentReferenceResolver resolver)
        {
            var contract = port.Contract is null ? null : await ResolveReferenceAsync(port.Contract,
                portPath + "/contractId", resolver, outputOptions).ConfigureAwait(false);
            var dependencies = new List<ResolvedProductContract>();
            // Consumers only need the published contract. Do not retrieve producer dependencies.
            for (var index = 0; !remote && index < port.Dependencies.Count; index++)
            {
                var dependency = await ResolveReferenceAsync(port.Dependencies[index], $"{portPath}/inputContracts/{index}", resolver).ConfigureAwait(false);
                if (dependency is not null) dependencies.Add(dependency);
            }
            return new(port, contract, dependencies);
        }

        private string Locate(DocumentReference reference, string referencingFile)
        {
            var key = reference.Version is null ? reference.Locator : $"{reference.Locator}@{reference.Version}";
            if (!locations.TryGetValue(key, out var locator) && !locations.TryGetValue(reference.Locator, out locator))
            {
                // A product document may supply local defaults, never additional trusted URI sources.
                if (declaredLocations.TryGetValue(key, out locator) || declaredLocations.TryGetValue(reference.Locator, out locator))
                    return DocumentReferenceResolver.ResolveRelativeFile(locator, Path.GetDirectoryName(referencingFile)!);
                throw new DefinitionResolutionException("ODPS_CONTRACT_MISSING", "No location is configured for the referenced contract.");
            }
            if (Uri.TryCreate(locator, UriKind.Absolute, out var uri) && !uri.IsFile)
            {
                if (trustedSource is null)
                    throw new DefinitionResolutionException("ODPS_CONTRACT_UNTRUSTED", "A trusted URI source must be configured for this contract.");
                return uri.AbsoluteUri;
            }
            return DocumentReferenceResolver.ResolveRelativeFile(locator, Path.GetDirectoryName(referencingFile)!);
        }

        private Task<DefinitionDocument> RetrieveAsync(string location)
        {
            if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.IsFile)
                return sources.ReadAsync(location);
            if (remoteDocuments.TryGetValue(location, out var cached)) return Task.FromResult(cached);
            if (remoteDocuments.Count >= 64)
                throw new DefinitionResolutionException("RES_LIMIT", "Resolution is limited to 64 trusted source documents.");
            return ReadRemoteAsync(uri, location);
        }

        private async Task<DefinitionDocument> ReadRemoteAsync(Uri uri, string location)
        {
            try
            {
                var text = await trustedSource!(uri, cancellationToken).ConfigureAwait(false);
                var documentBytes = System.Text.Encoding.UTF8.GetByteCount(text);
                remoteBytes += documentBytes;
                if (documentBytes > 4 * 1024 * 1024 || remoteBytes > 16 * 1024 * 1024)
                    throw new DefinitionResolutionException("RES_LIMIT", "The trusted contract exceeds the source size limit.");
                var syntax = DescriptorSyntaxValidation.Validate(text, cancellationToken);
                if (!syntax.Valid) throw new DefinitionResolutionException("RES_PARSE", "The referenced contract has invalid document syntax.");
                var document = new DefinitionDocument(location, syntax.Syntax!);
                remoteDocuments.Add(location, document);
                return document;
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or UnauthorizedAccessException)
            {
                throw new DefinitionResolutionException("RES_READ", "The trusted contract source is inaccessible.");
            }
        }

        private async Task<ResolvedProductContract?> ResolveReferenceAsync(ContractReference reference, string sourcePath,
            DocumentReferenceResolver resolver, ContractMappingOptions? mappingOptions = null)
        {
            try
            {
                var (document, _) = await resolver.ResolveAsync(reference.Id, path, new ProductContractDialect(reference)).ConfigureAwait(false);
                var baseUri = new Uri(new Uri(document.Path), ".");
                var validation = DescriptorValidation.Validate(document.Syntax.Text, "odcs", baseUri: baseUri, cancellationToken: cancellationToken);
                if (!validation.Valid)
                    throw new DefinitionResolutionException("ODPS_CONTRACT_INVALID", "The referenced ODCS contract failed validation.");
                var parsed = ContractDocument.Parse(document.Syntax, "odcs", baseUri);
                if (mappingOptions is not null) parsed = parsed with { MappingOptions = mappingOptions };
                var mapping = parsed.Map();
                if (!mapping.IsSuccessful)
                    throw new DefinitionResolutionException("ODPS_CONTRACT_INVALID", "The referenced ODCS contract cannot be mapped.");
                return new(reference, mapping.RequireValue(), baseUri) { Document = mappingOptions is null ? null : parsed };
            }
            catch (DefinitionResolutionException exception)
            {
                diagnostics.Add(new(exception.Code, MappingSeverity.Error, sourcePath, exception.Message));
                return null;
            }
            catch (Exception exception) when (exception is FormatException or ArgumentException or YamlDotNet.Core.YamlException or Newtonsoft.Json.JsonException)
            {
                diagnostics.Add(new("ODPS_CONTRACT_INVALID", MappingSeverity.Error, sourcePath, "The referenced ODCS contract could not be read."));
                return null;
            }
        }
    }

    private sealed class ProductContractDialect(ContractReference reference) : IDocumentReferenceDialect<YamlMappingNode>
    {
        public DocumentReference Parse(string ignored) => new(reference.Id, "odps", reference.Id, reference.Version, null);

        public void AssertVersion(DefinitionDocument document, DocumentReference ignored)
        {
            if (LocalDefinitionSources.Text(document.Syntax.Root, "kind") != "DataContract")
                throw new DefinitionResolutionException("ODPS_CONTRACT_KIND", "The referenced document must be an ODCS DataContract.");
            if (LocalDefinitionSources.Text(document.Syntax.Root, "id") != reference.Id)
                throw new DefinitionResolutionException("ODPS_CONTRACT_ID", "The referenced contract ID differs from the declared contract ID.");
            if (reference.Version is not null && LocalDefinitionSources.Text(document.Syntax.Root, "version") != reference.Version)
                throw new DefinitionResolutionException("ODPS_CONTRACT_VERSION", "The referenced contract version differs from the declared version.");
        }

        public YamlMappingNode Select(DefinitionDocument document, DocumentReference ignored) => document.Syntax.Root;
    }
}
