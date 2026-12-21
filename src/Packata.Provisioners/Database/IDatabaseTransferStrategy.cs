using DubUrl;
using DubUrl.Schema;
using Packata.Core.Reading;

namespace Packata.Provisioners.Database;

/// <summary>Optional integration that negotiates an additional transfer representation before any data is opened.</summary>
public interface IDatabaseTransferStrategy
{
    bool SupportsDestination(ConnectionUrl connection);
    ValueTask<DatabaseTransferPlan?> PrepareAsync(IDataEndpointReaderFactory readers, DataEndpointReadRequest request,
        ConnectionUrl destination, DatabaseObjectName target, CancellationToken cancellationToken);
}

/// <summary>A selected transfer, or an explicit indication of whether ordinary row reading is available.</summary>
/// <remarks>Once invoked, the selected write owns its source and must propagate errors without selecting another path.</remarks>
public sealed record DatabaseTransferPlan(Func<CancellationToken, Task>? WriteAsync, bool SupportsRows = true);

/// <summary>Reports a source and destination with no common supported representation.</summary>
public sealed class DatabaseTransferNotSupportedException(string assetId)
    : NotSupportedException($"No mutually supported transfer path is available for asset '{assetId}'.")
{
    public string Code { get; } = "database-transfer-unsupported";
    public string AssetId { get; } = assetId;
}
