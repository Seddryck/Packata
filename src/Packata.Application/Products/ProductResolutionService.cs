using Packata.Application.Resolution;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.Core.Products;
using YamlDotNet.RepresentationModel;

namespace Packata.Application.Products;

public sealed record ProductPortSelection(PortDirection Direction, string? Id = null, string? Name = null, string? Version = null);
public sealed record ResolvedProductContract(ContractReference Reference, DataContract Contract, Uri BaseUri);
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
    {
        var sources = new LocalDefinitionSources(cancellationToken);
        var path = Path.GetFullPath(productPath);
        var diagnostics = new List<MappingDiagnostic>();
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
        var selected = product.Ports;
        if (selection is not null)
        {
            if (string.IsNullOrWhiteSpace(selection.Id) == string.IsNullOrWhiteSpace(selection.Name))
                return new(product, [], [new("ODPS_PORT_SELECTION", MappingSeverity.Error, "$", "Select a port by ID or name, with its direction.")]);
            selected = product.Ports.Where(port => port.Direction == selection.Direction &&
                (!string.IsNullOrWhiteSpace(selection.Id) ? port.Id == selection.Id : port.Name == selection.Name) &&
                (selection.Version is null || port.Version == selection.Version)).ToArray();
            if (selected.Count != 1)
            {
                return new(product, [], [new("ODPS_PORT_SELECTION", MappingSeverity.Error, "$", selected.Count == 0
                    ? "The selected port was not found."
                    : "The port selection is ambiguous; use a stable port ID or name and version.")]);
            }
        }
        var remoteDocuments = new Dictionary<string, DefinitionDocument>(StringComparer.Ordinal);
        long remoteBytes = 0;
        var resolver = new DocumentReferenceResolver(RetrieveAsync, Locate);
        var results = new List<ResolvedProductPort>();
        var indices = new Dictionary<PortDirection, int>();
        foreach (var port in product.Ports)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var index = indices.GetValueOrDefault(port.Direction);
            indices[port.Direction] = index + 1;
            if (!selected.Contains(port)) continue;
            var portPath = $"$/{(port.Direction == PortDirection.Input ? "inputPorts" : "outputPorts")}/{index}";
            var contract = port.Contract is null ? null : await ResolveAsync(port.Contract, portPath + "/contractId").ConfigureAwait(false);
            var dependencies = new List<ResolvedProductContract>();
            for (var dependencyIndex = 0; dependencyIndex < port.Dependencies.Count; dependencyIndex++)
            {
                var dependency = await ResolveAsync(port.Dependencies[dependencyIndex], $"{portPath}/inputContracts/{dependencyIndex}").ConfigureAwait(false);
                if (dependency is not null) dependencies.Add(dependency);
            }
            results.Add(new(port, contract, dependencies));
        }
        return new(product, results, diagnostics);

        string Locate(DocumentReference reference, string referencingFile)
        {
            var key = reference.Version is null ? reference.Locator : $"{reference.Locator}@{reference.Version}";
            if (!locations.TryGetValue(key, out var locator) && !locations.TryGetValue(reference.Locator, out locator))
                throw new DefinitionResolutionException("ODPS_CONTRACT_MISSING", "No location is configured for the referenced contract.");
            if (Uri.TryCreate(locator, UriKind.Absolute, out var uri) && !uri.IsFile)
            {
                if (trustedSource is null)
                    throw new DefinitionResolutionException("ODPS_CONTRACT_UNTRUSTED", "A trusted URI source must be configured for this contract.");
                return uri.AbsoluteUri;
            }
            return DocumentReferenceResolver.ResolveRelativeFile(locator, Path.GetDirectoryName(referencingFile)!);
        }

        async Task<DefinitionDocument> RetrieveAsync(string location)
        {
            if (!Uri.TryCreate(location, UriKind.Absolute, out var uri) || uri.IsFile)
                return await sources.ReadAsync(location).ConfigureAwait(false);
            if (remoteDocuments.TryGetValue(location, out var cached)) return cached;
            if (remoteDocuments.Count >= 64)
                throw new DefinitionResolutionException("RES_LIMIT", "Resolution is limited to 64 trusted source documents.");
            try
            {
                var text = await trustedSource!(uri, cancellationToken).ConfigureAwait(false);
                remoteBytes += System.Text.Encoding.UTF8.GetByteCount(text);
                if (System.Text.Encoding.UTF8.GetByteCount(text) > 4 * 1024 * 1024 || remoteBytes > 16 * 1024 * 1024)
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

        async Task<ResolvedProductContract?> ResolveAsync(ContractReference reference, string sourcePath)
        {
            try
            {
                var (document, _) = await resolver.ResolveAsync(reference.Id, path, new ProductContractDialect(reference)).ConfigureAwait(false);
                var baseUri = new Uri(new Uri(document.Path), ".");
                var validation = DescriptorValidation.Validate(document.Syntax.Text, "odcs", baseUri: baseUri, cancellationToken: cancellationToken);
                if (!validation.Valid)
                    throw new DefinitionResolutionException("ODPS_CONTRACT_INVALID", "The referenced ODCS contract failed validation.");
                var mapping = ContractDocument.Parse(document.Syntax, "odcs", baseUri).Map();
                if (!mapping.IsSuccessful)
                    throw new DefinitionResolutionException("ODPS_CONTRACT_INVALID", "The referenced ODCS contract cannot be mapped.");
                return new(reference, mapping.RequireValue(), baseUri);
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
