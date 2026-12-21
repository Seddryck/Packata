using Apache.Arrow.Ipc;

namespace Packata.Provisioners.Arrow;

/// <summary>Optional source capability for callers that supply native Arrow streams.</summary>
/// <param name="OpenAsync">Opens a fresh, caller-owned stream only after transfer selection.</param>
/// <param name="SupportsRows">Whether the same endpoint also supports an ordinary IDataReader read.</param>
public sealed record ArrowEndpointRead(Func<CancellationToken, ValueTask<IArrowArrayStream>> OpenAsync, bool SupportsRows = true);
