namespace Packata.Core.Execution;

/// <summary>Calculates a value from decoded, validated observations.</summary>
internal interface ISlaPolicy<in TObservation, TResult>
{
    ValueTask<TResult> MeasureAsync(IAsyncEnumerable<TObservation> observations);
}
