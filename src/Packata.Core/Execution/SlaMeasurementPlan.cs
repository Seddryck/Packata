using System.Runtime.CompilerServices;
using Packata.Core.Contracts;

namespace Packata.Core.Execution;

internal sealed class SlaMeasurementPlan(SlaEvaluationBinding binding, SlaObservationWindow? window,
    TimeSpan? durationLimit, string? temporalIssue) : IMeasurementPlan
{
    internal const string NoFreshTimestamp = "SLA_NO_FRESH_TIMESTAMP";
    private const string InvalidPairCode = "SLA_INVALID_PAIR";
    private static readonly ISlaPolicy<(DateTimeOffset Start, DateTimeOffset End),
        (DateTimeOffset Start, DateTimeOffset End, TimeSpan Difference)?> TimestampDifference = new MaxTimestampDifference();

    public async ValueTask<RuleMeasurement> MeasureAsync(RuleExecutionContext context, CancellationToken cancellationToken)
    {
        if (temporalIssue is not null || window is not { } requested || requested.Start >= requested.End)
            return Incomplete(temporalIssue ?? "SLA_UNRESOLVED_WINDOW", "The measurement window or calendar threshold could not be resolved.");
        if (binding.Policy == SlaMeasurementPolicy.ContinuousRetainedCoverage && requested.End - requested.Start < durationLimit)
            return Incomplete("SLA_RETENTION_WINDOW_TOO_SHORT", "The observation window cannot establish the required retention.");
        if (context.SlaObservations is not { } run || string.IsNullOrWhiteSpace(run.SnapshotId))
            return Incomplete("SLA_OBSERVATIONS_MISSING", "The run must supply an observation source and snapshot identity.");

        var request = new SlaObservationRequest(binding, run.SnapshotId, context.ObservationTime, requested);
        var snapshot = await run.Source.ObserveAsync(request, cancellationToken).ConfigureAwait(false);
        var finding = ValidateSnapshot(snapshot, request);
        return finding ?? await MeasureSnapshotAsync(snapshot!.Rows, request, context.Limits.MaxRows, cancellationToken).ConfigureAwait(false);
    }

    private static RuleMeasurement? ValidateSnapshot(SlaObservationSnapshot? snapshot, SlaObservationRequest request)
    {
        if (snapshot is null)
            return Incomplete("SLA_OBSERVATIONS_MISSING", "The requested observations are unavailable.");
        if (snapshot.SnapshotId != request.SnapshotId || snapshot.AsOf != request.ObservationTime)
            return Incomplete("SLA_SNAPSHOT_MISMATCH", "The observations do not match the run snapshot and reference time.");
        if (!snapshot.Complete || snapshot.Coverage.Start > request.Window.Start || snapshot.Coverage.End < request.Window.End
            || snapshot.Coverage.End > snapshot.AsOf)
            return Incomplete("SLA_PARTIAL_WINDOW", "The observation source does not certify coverage of the entire required window.");
        return null;
    }

    private async ValueTask<RuleMeasurement> MeasureSnapshotAsync(IAsyncEnumerable<IReadOnlyDictionary<string, object?>> source,
        SlaObservationRequest request, long rowLimit, CancellationToken cancellationToken)
    {
        var population = 0L;
        var rows = CountedRows(cancellationToken);
        var measurement = await MeasureRowsAsync(rows, request).ConfigureAwait(false);
        return measurement with { Population = population };

        async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> CountedRows([EnumeratorCancellation] CancellationToken token)
        {
            await foreach (var row in source.WithCancellation(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (population == rowLimit)
                    throw new IncompleteRuleInputException("ROW_BUDGET");
                population++;
                yield return row;
            }
        }
    }

    private async ValueTask<RuleMeasurement> MeasureRowsAsync(IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows,
        SlaObservationRequest request)
    {
        switch (binding.Policy)
        {
            case SlaMeasurementPolicy.AgeOfLatestTimestamp:
            {
                var date = binding.TemporalSemantics?.EventTime?.IsDate == true;
                var reference = date ? new DateTimeOffset(request.ObservationTime.UtcDateTime.Date) : request.ObservationTime;
                var policy = new LatestTimestampAge(reference);
                var latest = await policy.MeasureAsync(ReadTimestampsAsync(rows, request.Window, date)).ConfigureAwait(false);
                if (latest is { } value)
                {
                    return new(QualityValue.From(value.Age), Evidence: [Evidence("latestTimestamp",
                        date ? DateOnly.FromDateTime(value.Timestamp.UtcDateTime) : (object)value.Timestamp)]);
                }
                return binding.TemporalSemantics is null ? Empty()
                    : new(null, Diagnostics: [new(NoFreshTimestamp, "The complete scan found no non-null timestamp.")]);
            }
            case SlaMeasurementPolicy.MaximumPairedDeliveryLatency:
            {
                try
                {
                    var worst = await TimestampDifference.MeasureAsync(ReadTimestampPairsAsync(rows, request.Window)).ConfigureAwait(false);
                    return worst is { } value
                        ? new(QualityValue.From(value.Difference), Evidence:
                            [Evidence("sourceTimestamp", value.Start), Evidence("deliveryTimestamp", value.End)])
                        : Empty();
                }
                catch (IncompleteRuleInputException exception) when (exception.Code == InvalidPairCode)
                {
                    return Incomplete(InvalidPairCode, "A delivery precedes its paired source event.");
                }
            }
            case SlaMeasurementPolicy.MaximumTimeSinceUpdate:
                return await FrequencyAsync(rows, request.Window).ConfigureAwait(false);
            case SlaMeasurementPolicy.ContinuousRetainedCoverage:
                return await RetentionAsync(rows, request.Window).ConfigureAwait(false);
            default:
                return await AvailabilityAsync(rows, request.Window).ConfigureAwait(false);
        }
    }

    // Sources select rows. Validate their window and decode their fields before calculating.
    private async IAsyncEnumerable<DateTimeOffset> ReadTimestampsAsync(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows, SlaObservationWindow requested, bool date)
    {
        await foreach (var row in rows.ConfigureAwait(false))
        {
            if (binding.TemporalSemantics is null)
            {
                var bounded = Timestamp(row, binding.TimestampField);
                RequireInWindow(bounded, requested, includeEnd: true);
                yield return bounded;
                continue;
            }

            if (!row.TryGetValue(binding.TimestampField, out var value))
                throw new IncompleteRuleInputException("SLA_TIMESTAMP_COLUMN_UNAVAILABLE");
            if (value is null or DBNull) continue;
            var timestamp = date ? DateTimestamp(value) : SlaObservationTime.Timestamp(value, binding.SourceTimeZone);
            yield return timestamp;
        }
    }

    private static DateTimeOffset DateTimestamp(object value) => value switch
    {
        DateOnly day => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
        DateTime day when day.TimeOfDay == TimeSpan.Zero => new DateTimeOffset(DateTime.SpecifyKind(day, DateTimeKind.Utc)),
        _ => throw new IncompleteRuleInputException("SLA_TIMESTAMP_MISSING_OR_INVALID")
    };

    private async IAsyncEnumerable<(DateTimeOffset Start, DateTimeOffset End)> ReadTimestampPairsAsync(
        IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows, SlaObservationWindow requested)
    {
        await foreach (var row in rows.ConfigureAwait(false))
        {
            var (start, end) = ReadTimestampPair(row);
            if (!binding.ScanEntireSource) RequireInWindow(end, requested, includeEnd: false);
            if (start > end)
                throw new IncompleteRuleInputException(InvalidPairCode);
            yield return (start, end);
        }
    }

    private async ValueTask<RuleMeasurement> FrequencyAsync(IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows, SlaObservationWindow requested)
    {
        DateTimeOffset? previous = null;
        var maximum = TimeSpan.Zero;
        await foreach (var row in rows.ConfigureAwait(false))
        {
            var timestamp = Timestamp(row, binding.TimestampField);
            if (timestamp > requested.End)
                throw new IncompleteRuleInputException("SLA_OUT_OF_WINDOW_TIMESTAMP");
            if (previous is { } earlier)
            {
                if (timestamp <= requested.Start || timestamp < earlier)
                    return Incomplete("SLA_INVALID_UPDATE_HISTORY", "Updates after the initial anchor must be ordered within the window.");
                maximum = Max(maximum, timestamp - earlier);
            }
            else if (timestamp > requested.Start)
            {
                return Incomplete("SLA_MISSING_UPDATE_ANCHOR", "Frequency requires the last update at or before the window start.");
            }
            previous = timestamp;
        }

        return previous is { } last
            ? new(QualityValue.From(Max(maximum, requested.End - last)), Evidence: [Evidence("lastUpdate", last)])
            : Empty();
    }

    private async ValueTask<RuleMeasurement> RetentionAsync(IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows, SlaObservationWindow requested)
    {
        var endOfCoverage = requested.Start;
        var continuousStart = requested.Start;
        await foreach (var row in rows.ConfigureAwait(false))
        {
            var (start, end) = ReadTimestampPair(row);
            if (!ValidInterval(start, end, endOfCoverage, requested.End))
                return InvalidInterval();
            if (start > endOfCoverage)
                continuousStart = start;
            endOfCoverage = end;
        }

        if (endOfCoverage == requested.Start)
            return Empty();
        var coverage = endOfCoverage == requested.End ? requested.End - continuousStart : TimeSpan.Zero;
        return new(QualityValue.From(coverage), Evidence: [Evidence("lastRetainedEnd", endOfCoverage)]);
    }

    private async ValueTask<RuleMeasurement> AvailabilityAsync(IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows, SlaObservationWindow requested)
    {
        var monitoredThrough = requested.Start;
        var availableTicks = 0L;
        await foreach (var row in rows.ConfigureAwait(false))
        {
            var (start, end) = ReadTimestampPair(row);
            if (!ValidInterval(start, end, monitoredThrough, requested.End))
                return InvalidInterval();
            if (start != monitoredThrough)
                return MonitoringGap();
            if (!row.TryGetValue(binding.AvailabilityField!, out var status) || status is not bool up)
                return Incomplete("SLA_MISSING_STATUS", "Every monitoring interval needs an explicit boolean availability status.");
            if (up)
                availableTicks += (end - start).Ticks;
            monitoredThrough = end;
        }

        if (monitoredThrough == requested.Start)
            return Empty();
        if (monitoredThrough != requested.End)
            return MonitoringGap();
        return new(QualityValue.From(availableTicks), Evidence:
            [Evidence("availableTicks", availableTicks), Evidence("monitoredTicks", (requested.End - requested.Start).Ticks)]);
    }

    private (DateTimeOffset Start, DateTimeOffset End) ReadTimestampPair(IReadOnlyDictionary<string, object?> row)
        => (Timestamp(row, binding.TimestampField), Timestamp(row, binding.EndTimestampField!, endTimestamp: true));

    private static bool ValidInterval(DateTimeOffset start, DateTimeOffset end, DateTimeOffset previousEnd, DateTimeOffset windowEnd)
        => start >= previousEnd && end > start && end <= windowEnd;

    private static RuleMeasurement InvalidInterval()
        => Incomplete("SLA_INVALID_INTERVAL", "Intervals must be ordered, non-overlapping and clipped to the measurement window.");

    private static RuleMeasurement MonitoringGap()
        => Incomplete("SLA_MONITORING_GAP", "Availability requires explicit monitoring status throughout the window.");

    private DateTimeOffset Timestamp(IReadOnlyDictionary<string, object?> row, string field, bool endTimestamp = false)
    {
        row.TryGetValue(field, out var value);
        return SlaObservationTime.Timestamp(value, endTimestamp ? binding.EndSourceTimeZone ?? binding.SourceTimeZone : binding.SourceTimeZone);
    }

    private static void RequireInWindow(DateTimeOffset timestamp, SlaObservationWindow requested, bool includeEnd)
    {
        if (timestamp < requested.Start || (includeEnd ? timestamp > requested.End : timestamp >= requested.End))
            throw new IncompleteRuleInputException("SLA_OUT_OF_WINDOW_TIMESTAMP");
    }

    private static RuleEvidence Evidence(string name, object value) => new(name, QualityValue.From(value));

    private static RuleMeasurement Empty() => Incomplete("SLA_EMPTY_OBSERVATIONS", "The measurement has no observation rows.");

    private static RuleMeasurement Incomplete(string code, string message)
        => new(null, Complete: false, Diagnostics: [new(code, message)]);

    private static TimeSpan Max(TimeSpan first, TimeSpan second) => first > second ? first : second;
}
