using System.Data;
using Packata.Core.Contracts;

namespace Packata.Core.Reading;

/// <summary>Opens tabular data from a canonical endpoint without retaining request state.</summary>
public interface IDataEndpointReaderFactory
{
    ValueTask<IDataReader> OpenAsync(DataEndpoint endpoint, DataSchema? schema = null,
        CancellationToken cancellationToken = default);

    ValueTask<IDataReader> OpenAsync(DataEndpointReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IndexedRead is not null)
            throw new NotSupportedException("This reader factory does not support indexed lookups.");
        if (request.TimestampWindow is not null)
            throw new NotSupportedException("This reader factory does not support timestamp window reads.");
        if (request.Scope is not null)
            throw new NotSupportedException("This reader factory does not support execution scopes.");
        if (request.DerivedCsv is not null)
            throw new NotSupportedException("This reader factory does not support derived CSV assets.");
        return OpenAsync(request.Endpoint, request.Schema, cancellationToken);
    }
}

/// <summary>Optional capability discovery for an endpoint read. Discovery must not open or consume data.</summary>
public interface IDataEndpointReadCapabilities
{
    ValueTask<T?> GetCapabilityAsync<T>(DataEndpointReadRequest request, CancellationToken cancellationToken = default)
        where T : class;
}

/// <summary>Describes an endpoint read together with asset-specific context.
/// Supply Contract when resolving same-package category-table references.</summary>
public sealed record DataEndpointReadRequest(
    DataEndpoint Endpoint,
    DataSchema? Schema = null,
    string? AssetPath = null,
    DataContract? Contract = null)
{
    public Execution.BoundRuleScope? Scope { get; init; }
    public IndexedRead? IndexedRead { get; init; }
    public TimestampWindowRead? TimestampWindow { get; init; }
    /// <summary>Describes a CSV projection whose endpoint belongs to the source asset.</summary>
    /// <value>The derived asset and source schema, when requested.</value>
    public DerivedCsvRead? DerivedCsv { get; init; }

    /// <summary>Whether the request needs no specialized filtering or projection.</summary>
    public bool IsOrdinaryRead() => Scope is null && IndexedRead is null && TimestampWindow is null && DerivedCsv is null;
}

/// <summary>Identifies the output asset and the schema of its physical CSV source.</summary>
public sealed record DerivedCsvRead(DataAsset Asset, DataSchema SourceSchema)
{
    public string? ExternalReference { get; init; }
}

/// <summary>Reads the requested physical columns within a start-inclusive, end-exclusive timestamp range.</summary>
public sealed record TimestampWindowRead(string TimestampField, DateTimeOffset Start, DateTimeOffset End,
    IReadOnlyList<string> Columns);

/// <summary>Resolves canonical path values to owned streams.</summary>
public interface IEndpointStreamResolver
{
    ValueTask<Stream> OpenAsync(string path, CancellationToken cancellationToken = default);
}
