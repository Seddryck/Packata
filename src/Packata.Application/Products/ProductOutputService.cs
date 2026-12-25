using Packata.Core.Contracts;
using Packata.Core.Products;
using Packata.Core.Reading;
using Packata.OpenDataContract.ServerTypes;
using OdcsContract = Packata.OpenDataContract.DataContract;

namespace Packata.Application.Products;

public sealed record ProductAssetSelection(string? AssetId = null, string? PublishServer = null, int? BindingIndex = null);
public sealed record ProductOutputAsset(DataAsset Asset, int BindingIndex, DataEndpointReadRequest Request,
    Uri SourceBaseUri, OdcsPublication? Publication);
public sealed record ProductOutputPlan(ProductIdentity Product, DataPort Port, DataContract Contract,
    Uri BaseUri, IReadOnlyList<ProductOutputAsset> Assets);

/// <summary>Plans local output reads for both preview and publication, or an explicit remote API read.</summary>
public static class ProductOutputService
{
    /// <summary>Project local physical columns into the same declared names and order as publication.</summary>
    public static async Task<DataPreviewSample> PreviewAsync(ProductOutputAsset output, IDataEndpointReaderFactory readers,
        DataPreviewOptions options, HttpApiPreview? api = null, CancellationToken cancellationToken = default)
    {
        if (output.Request.Endpoint.Kind == EndpointKind.Api)
        {
            return await new DataPreviewService(readers, api ?? new HttpApiPreview())
                .ReadAsync(output.Request, options, cancellationToken).ConfigureAwait(false);
        }

        var fields = output.Asset.Schema!.Fields;
        var ordinals = DataPreviewService.SelectColumns(fields.Select(field => field.Name).ToArray(), options);
        var selected = ordinals.Select(index => fields[index]).ToArray();
        var physical = selected.Select(field => field.PhysicalName ?? field.Name).ToArray();
        var sample = await new DataPreviewService(readers).ReadAsync(output.Request, options with { Columns = physical }, cancellationToken)
            .ConfigureAwait(false);
        return sample with { Columns = selected.Select((field, index) => sample.Columns[index] with { Name = field.Name }).ToArray() };
    }

    public static async Task<MappingResult<ProductOutputPlan>> PlanAsync(string productPath, string portId,
        IReadOnlyDictionary<string, string> locations, IReadOnlyList<ProductAssetSelection> selections,
        bool remote = false, ContractMappingOptions? mappingOptions = null, CancellationToken cancellationToken = default)
    {
        // External transformations inherit this setting when they map their own source descriptors.
        var options = mappingOptions ?? ContractMappingOptions.Default;
        options = options with { Odcs = options.Odcs with { ExcludeApiServers = !remote } };
        var resolution = await ProductResolutionService.ResolveOutputAsync(productPath, locations, portId, options, remote, cancellationToken)
            .ConfigureAwait(false);
        if (!resolution.Complete) return new(null, resolution.Diagnostics);
        var port = resolution.Ports.Single();
        if (port.Contract is not { Document: { } document } output)
            return Failure("ODPS_CONTRACT_MISSING", "The selected output port must reference an ODCS contract.");

        try
        {
            var selected = SelectRoutes(port.Port, selections);
            var assets = await SelectAssetsAsync(document, output.Contract, selected, remote, cancellationToken).ConfigureAwait(false);
            return new(new(resolution.Product!.Identity, port.Port, output.Contract, output.BaseUri, assets), resolution.Diagnostics);
        }
        catch (ContractAssetSelectionException error) { return Failure("ODPS_OUTPUT_ASSET", error.Message); }
        catch (DataPreviewSelectionException error) { return Failure("ODPS_OUTPUT_BINDING", error.Message); }
    }

    private static IReadOnlyList<ProductAssetSelection> SelectRoutes(DataPort port, IReadOnlyList<ProductAssetSelection> selections)
    {
        if (selections.Count == 0) selections = [new()];
        var routes = ProductBindings.Read(port.Extensions, "routes");
        if (routes.Count == 0) return selections;
        if (selections is [{ AssetId: null, PublishServer: null } all])
            return routes.Select(route => new ProductAssetSelection(route.Key, route.Value, all.BindingIndex)).ToArray();

        return selections.Select(selection =>
        {
            var id = selection.AssetId ?? (routes.Count == 1 ? routes.Keys.Single() : null);
            if (id is null || !routes.TryGetValue(id, out var server)
                || (selection.PublishServer is not null && selection.PublishServer != server))
                throw Invalid("Select an asset and API server exposed by this output port.");
            return selection with { AssetId = id, PublishServer = server };
        }).ToArray();
    }

    private static async Task<List<ProductOutputAsset>> SelectAssetsAsync(ContractDocument document,
        DataContract contract, IReadOnlyList<ProductAssetSelection> selections, bool remote, CancellationToken cancellationToken)
    {
        var native = (OdcsContract)document.NativeDocument;
        var servers = native.Servers.OfType<ApiServer>().ToArray();
        var assets = new List<ProductOutputAsset>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? authority = null;
        foreach (var selection in selections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = SelectAsset(contract, selection.AssetId, ids);
            var publication = SelectPublication(native, servers, selection.PublishServer, remote);
            if (publication is not null)
            {
                var url = publication.Url;
                authority ??= url.Authority;
                if (url.Authority != authority || !paths.Add(Uri.UnescapeDataString(url.AbsolutePath).TrimEnd('/')))
                    throw Invalid("Publication URLs must use one host and port with distinct routes. Use --route ASSET=SERVER.");
            }
            assets.Add(await BindAsync(document, contract, asset, selection.BindingIndex, publication, remote, cancellationToken)
                .ConfigureAwait(false));
        }
        return assets;
    }

    private static DataAsset SelectAsset(DataContract contract, string? assetId, HashSet<string> selected)
    {
        var id = assetId ?? (contract.Assets is [var only] ? only.Id
            : throw Invalid("Select an output asset with --asset or supply explicit --route mappings."));
        var asset = ContractInferenceService.SelectAsset(contract, id);
        if (!selected.Add(id) || asset.Schema is not { Fields.Count: > 0 })
            throw Invalid("Select each output asset once and supply a declared schema with fields.");
        return asset;
    }

    private static OdcsPublication? SelectPublication(OdcsContract contract, ApiServer[] servers, string? name, bool remote)
    {
        if (name is null && servers.Length == 0 && !remote) return null;
        if (name is null && servers.Length != 1)
            throw Invalid("Select a declared API server with --publish-server or specify --route ASSET=SERVER.");
        return OdcsPublication.Select(contract, name ?? servers[0].Server, remote);
    }

    private static async Task<ProductOutputAsset> BindAsync(ContractDocument document, DataContract contract,
        DataAsset asset, int? binding, OdcsPublication? publication, bool remote, CancellationToken cancellationToken)
    {
        if (remote)
        {
            if (binding is not null || publication?.Format is not ("ndjson" or "arrow"))
                throw Invalid("Remote preview requires a declared NDJSON or Arrow API and no local binding.");
            var api = DataPreviewService.SelectApiRequest(contract, asset, publication.Server);
            return new(asset, 0, api, document.BaseUri!, publication);
        }

        var external = await DataPreviewService.SelectExternalRequestAsync(document, asset, binding, cancellationToken)
            .ConfigureAwait(false);
        var request = external?.Request ?? DataPreviewService.SelectRequest(contract, asset, binding);
        return new(asset, binding ?? 0, request, external?.BaseUri ?? document.BaseUri!, publication);
    }

    private static DataPreviewSelectionException Invalid(string message) => new(DataPreviewSelectionFailure.Binding, message);

    private static MappingResult<ProductOutputPlan> Failure(string code, string message)
        => new(null, [new(code, MappingSeverity.Error, "$/outputPorts", ContractJson.Redact(message))]);
}
