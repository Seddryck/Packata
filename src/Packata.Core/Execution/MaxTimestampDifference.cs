namespace Packata.Core.Execution;

internal sealed class MaxTimestampDifference
    : ISlaPolicy<(DateTimeOffset Start, DateTimeOffset End), (DateTimeOffset Start, DateTimeOffset End, TimeSpan Difference)?>
{
    public async ValueTask<(DateTimeOffset Start, DateTimeOffset End, TimeSpan Difference)?> MeasureAsync(
        IAsyncEnumerable<(DateTimeOffset Start, DateTimeOffset End)> observations)
    {
        (DateTimeOffset Start, DateTimeOffset End, TimeSpan Difference)? maximum = null;
        await foreach (var (start, end) in observations.ConfigureAwait(false))
        {
            var difference = end - start;
            if (maximum is null || difference > maximum.Value.Difference)
                maximum = (start, end, difference);
        }
        return maximum;
    }
}
