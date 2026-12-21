using System.Data;
using System.Data.Common;
using Packata.Core.Contracts;
using Packata.Core.Reading;

namespace Packata.Application;

public sealed record DataPreviewOptions(int Limit = 20, IReadOnlyList<string>? Columns = null,
    bool RequireUniqueColumnNames = true, bool StructureOnly = false);
public sealed record DataPreviewColumn(string Name, string Type);
public sealed record DataPreviewSample(IReadOnlyList<DataPreviewColumn> Columns, IReadOnlyList<object?[]> Rows)
{
    public bool IsPartial { get; init; }
}
public enum DataPreviewSelectionFailure { Binding,
    Endpoint,
    Column }

/// <summary>A selection failure that hosts can project into their own diagnostics.</summary>
public sealed class DataPreviewSelectionException(DataPreviewSelectionFailure failure, string message) : Exception(message)
{
    public DataPreviewSelectionFailure Failure { get; } = failure;
}

/// <summary>
/// Coordinates explicit, bounded data preview. Hosts supply reader capabilities and access policy;
/// the service owns each opened reader for the duration of the operation.
/// </summary>
public sealed class DataPreviewService(IDataEndpointReaderFactory readers, HttpApiPreview? api = null)
{
    public static DataEndpointReadRequest SelectApiRequest(DataContract contract, DataAsset asset, string server, string? format = null)
    {
        if (contract.Endpoints.Where(endpoint => endpoint.Id == server).ToArray() is not [DataEndpoint { Kind: EndpointKind.Api } endpoint])
            throw new DataPreviewSelectionException(DataPreviewSelectionFailure.Endpoint, "Select a unique API endpoint by server name.");
        if (format is not null) endpoint = endpoint with { Format = new DataFormat(format) };
        return new(endpoint, asset.Schema, Contract: contract);
    }

    /// <summary>Resolves a binding without acquiring credentials, connectors or resource data.</summary>
    public static DataEndpointReadRequest SelectRequest(DataContract contract, DataAsset asset, int? bindingIndex = null)
    {
        var transforms = asset.Lineage.Where(lineage => lineage.IsComputed).ToArray();
        if (transforms.Length == 0) return SelectBinding(contract, asset, bindingIndex);

        if (transforms.Any(transform => (transform.UnitConversion is not null || FieldLineage.IsUnitConversionLogic(transform.Logic))))
            return UnitConversionBinding.SelectLocal(contract, asset, transforms, bindingIndex);
        var source = ResolveProjectionSource(contract, asset, transforms);
        return SelectBinding(contract, source, bindingIndex) with
        {
            Schema = asset.Schema,
            DerivedCsv = new(asset, source.Schema!)
        };
    }

    private static DataAsset ResolveProjectionSource(DataContract contract, DataAsset asset, FieldLineage[] transforms)
    {
        var first = transforms[0];
        var matches = first.Sources is [{ AssetId: { } sourceId }]
            ? contract.Assets.Where(candidate => candidate.Id == sourceId).ToArray() : [];
        if (matches is not [{ Schema: not null } source] || source.Id == asset.Id
            || source.Lineage.Any(lineage => lineage.IsComputed))
            throw InvalidProjectionSource(asset, first);

        foreach (var transform in transforms)
        {
            if (transform.Sources is not [{ AssetId: { } transformSourceId }] || transformSourceId != source.Id)
                throw InvalidProjectionSource(asset, transform);
        }

        return source;
    }

    private static DataPreviewSelectionException InvalidProjectionSource(DataAsset asset, FieldLineage transform) =>
        new(DataPreviewSelectionFailure.Binding,
            $"Asset '{asset.Id}', property '{string.Join(".", transform.TargetPath)}': Expressif transformations must reference the same single physical source asset with a schema.");

    /// <summary>Resolves an explicitly referenced local CSV source and its descriptor base URI.</summary>
    public static Task<(DataEndpointReadRequest Request, Uri BaseUri)?> SelectExternalRequestAsync(
        ContractDocument document, DataAsset asset, int? bindingIndex = null, CancellationToken cancellationToken = default)
        => ExternalCsvProjection.SelectAsync(document, asset, bindingIndex, cancellationToken);

    internal static DataEndpointReadRequest SelectBinding(DataContract contract, DataAsset asset, int? bindingIndex)
    {
        if (bindingIndex is null && asset.EndpointBindings.Count != 1)
        {
            throw new DataPreviewSelectionException(DataPreviewSelectionFailure.Binding,
                $"Asset '{asset.Id}' must have exactly one endpoint binding for preview; none or multiple bindings cannot be selected automatically.");
        }

        var index = bindingIndex ?? 0;
        if (index < 0 || index >= asset.EndpointBindings.Count)
            throw new DataPreviewSelectionException(DataPreviewSelectionFailure.Binding, "The selected endpoint binding does not exist.");
        var binding = asset.EndpointBindings[index];
        var endpoints = contract.Endpoints.Where(endpoint => endpoint.Id == binding.EndpointId).ToArray();
        if (endpoints.Length != 1)
        {
            throw new DataPreviewSelectionException(DataPreviewSelectionFailure.Endpoint,
                $"Endpoint '{binding.EndpointId}' for asset '{asset.Id}' could not be resolved uniquely.");
        }

        return new(endpoints[0], asset.Schema, binding.AssetPath ?? asset.PhysicalName ?? asset.Name, contract);
    }

    public async Task<DataPreviewSample> ReadAsync(DataEndpointReadRequest request, DataPreviewOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Limit);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Endpoint.Kind == EndpointKind.Api && api is not null)
            return await api.ReadAsync(request, options, cancellationToken).ConfigureAwait(false);
        using var reader = await readers.OpenAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // Streaming readers can discover headers/schema on their first read.
        var hasRow = await NextAsync(reader, cancellationToken).ConfigureAwait(false);
        var names = options.StructureOnly && reader is IOriginalColumnNames { OriginalColumnNames: { } original }
            ? original.ToArray() : Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        if (!options.StructureOnly && !hasRow && names.Length == 0 && request.Schema is { Fields.Count: > 0 } schema)
            names = schema.Fields.Select(field => field.Name).ToArray();
        var ordinals = SelectColumns(names, options);
        var columns = ordinals.Select(index => new DataPreviewColumn(names[index],
            DeclaredType(request.Schema, names[index]) ?? (hasRow ? reader.GetFieldType(index)?.Name : null) ?? "unknown")).ToArray();
        if (options.StructureOnly) return new(columns, []);
        var rows = new List<object?[]>();
        while (hasRow)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add(ordinals.Select(index => reader.IsDBNull(index) ? null : reader.GetValue(index)).ToArray());
            if (rows.Count == options.Limit) break;
            hasRow = await NextAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(columns, rows);
    }

    internal static int[] SelectColumns(string[] names, DataPreviewOptions options)
    {
        // Positional viewers can retain repeated headers; named projection must always be unique.
        if (options.Columns is null && !options.RequireUniqueColumnNames)
            return Enumerable.Range(0, names.Length).ToArray();
        return (options.Columns ?? names).Select(name =>
        {
            var matches = Enumerable.Range(0, names.Length).Where(index => names[index] == name).ToArray();
            return matches.Length == 1 ? matches[0] : throw new DataPreviewSelectionException(DataPreviewSelectionFailure.Column,
                $"Column '{name}' is unknown or ambiguous. Select exact, unique field names.");
        }).ToArray();
    }

    internal static string? DeclaredType(DataSchema? schema, string name)
    {
        var field = schema?.Fields.FirstOrDefault(value => value.Name == name);
        return field?.LogicalType ?? field?.PhysicalType;
    }

    private static async ValueTask<bool> NextAsync(IDataReader reader, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hasRow = reader is DbDataReader asyncReader
            ? await asyncReader.ReadAsync(cancellationToken).ConfigureAwait(false) : reader.Read();
        cancellationToken.ThrowIfCancellationRequested();
        return hasRow;
    }
}
