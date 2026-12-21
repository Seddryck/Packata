using Apache.Arrow;
using Apache.Arrow.Ipc;
using DubUrl;
using DubUrl.Adbc;
using DubUrl.Querying;
using DubUrl.Schema;
using Packata.Core.Reading;
using Packata.Database;
using Packata.Provisioners.Database;

namespace Packata.Provisioners.Arrow;

/// <summary>Prefers native Arrow streams when both endpoints support the selected transfer.</summary>
public sealed class ArrowTransferStrategy : IDatabaseTransferStrategy
{
    public ArrowTransferStrategy()
    {
        // Installed connector packs share the optional ADBC API from the host load context.
        // Load it before the connection service resolves provider modules.
        _ = typeof(AdbcProviderFactory).Assembly.GetName();
    }

    bool IDatabaseTransferStrategy.SupportsDestination(ConnectionUrl connection)
        => HasArrowDestination(connection);

    private static bool HasArrowDestination(ConnectionUrl connection)
        => connection.TryGetCapability<ArrowBulkCopyCapability>(out var capability) && capability is not null;

    public async ValueTask<DatabaseTransferPlan?> PrepareAsync(IDataEndpointReaderFactory readers,
        DataEndpointReadRequest request, ConnectionUrl destination, DatabaseObjectName target, CancellationToken cancellationToken)
    {
        if (readers is not IDataEndpointReadCapabilities capabilities)
            return null;

        var source = await capabilities.GetCapabilityAsync<ArrowEndpointRead>(request, cancellationToken).ConfigureAwait(false);
        // The current ingestion contract takes an unqualified table and an optional schema.
        if (target.Catalog is not null || target.Database is not null || !HasArrowDestination(destination))
            return new(null, source?.SupportsRows ?? true);

        source ??= await ResolveDatabaseArrowSourceAsync(capabilities, request, cancellationToken).ConfigureAwait(false);
        if (source is null) return null;
        return new(token => WriteArrowAsync(source, destination, target, token), source.SupportsRows);
    }

    private static async ValueTask<ArrowEndpointRead?> ResolveDatabaseArrowSourceAsync(IDataEndpointReadCapabilities capabilities,
        DataEndpointReadRequest request, CancellationToken cancellationToken)
    {
        var query = await capabilities.GetCapabilityAsync<DatabaseQueryEndpoint>(request, cancellationToken).ConfigureAwait(false);
        return query?.Connection.ProviderFactory is AdbcProviderFactory
            ? new(token => OpenArrowAsync(query, token)) : null;
    }

    private static async Task WriteArrowAsync(ArrowEndpointRead source, ConnectionUrl destination,
        DatabaseObjectName target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = await source.OpenAsync(cancellationToken).ConfigureAwait(false);
        await destination.BulkCopyArrowAsync(target.Name, stream, target.Schema, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<IArrowArrayStream> OpenArrowAsync(DatabaseQueryEndpoint query,
        CancellationToken cancellationToken)
    {
        var database = new DatabaseUrl(query.Connection, new(), NullQueryLogger.Instance);
        try
        {
            var stream = await database.ExecuteArrowStreamAsync(query.Query, cancellationToken).ConfigureAwait(false);
            return new OwnedArrowStream(stream, database);
        }
        catch { database.Dispose(); throw; }
    }

    private sealed class OwnedArrowStream(IArrowArrayStream stream, DatabaseUrl database) : IArrowArrayStream
    {
        public Apache.Arrow.Schema Schema => stream.Schema;
        public ValueTask<RecordBatch?> ReadNextRecordBatchAsync(CancellationToken cancellationToken = default)
            => stream.ReadNextRecordBatchAsync(cancellationToken);
        public void Dispose()
        {
            try { stream.Dispose(); }
            finally { database.Dispose(); }
        }
    }
}
