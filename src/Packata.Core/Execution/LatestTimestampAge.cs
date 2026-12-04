namespace Packata.Core.Execution;

internal sealed class LatestTimestampAge(DateTimeOffset observationTime)
    : ISlaPolicy<DateTimeOffset, (DateTimeOffset Timestamp, TimeSpan Age)?>
{
    public async ValueTask<(DateTimeOffset Timestamp, TimeSpan Age)?> MeasureAsync(IAsyncEnumerable<DateTimeOffset> observations)
    {
        DateTimeOffset? latest = null;
        await foreach (var timestamp in observations.ConfigureAwait(false))
        {
            if (latest is null || timestamp > latest)
                latest = timestamp;
        }
        return latest is { } maximum ? (maximum, observationTime - maximum) : null;
    }
}
