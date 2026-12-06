using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using Packata.Application;
using Packata.Core.Contracts;
using Packata.Core.Execution;
using Packata.Core.Reading;
using Packata.Database;

namespace Packata.Cli;

internal sealed class SlaEndpointObservations(DataContract contract, IDataEndpointReaderFactory readers, long maxRows) : ISlaObservationSource
{
    public const string SourceId = "endpoint";

    private static readonly string[] InstantFormats = ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"];
    private static readonly string[] LocalFormats = ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"];

    public ValueTask<SlaObservationSnapshot?> ObserveAsync(SlaObservationRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var binding = request.Binding;
        if (binding.SourceId != SourceId)
            throw new IncompleteRuleInputException("SLA_SOURCE_UNSUPPORTED");

        // The compiler has already validated asset and endpoint IDs against the contract.
        var asset = contract.Assets.Single(candidate => candidate.Id == binding.Target.AssetId);
        var indices = Enumerable.Range(0, asset.EndpointBindings.Count)
            .Where(index => asset.EndpointBindings[index].EndpointId == binding.EndpointId).Take(2).ToArray();
        if (indices.Length > 1 || (indices.Length == 0 && asset.EndpointBindings.Count > 0))
            throw new IncompleteRuleInputException("SLA_ENDPOINT_BINDING_UNRESOLVED");

        // Read physical values so schema projection cannot create a missing timestamp column.
        // When mapping did not infer a pairing, the SLA binding explicitly supplies it.
        var input = indices.Length == 1
            ? DataPreviewService.SelectRequest(contract, asset, indices[0]) with { Schema = null }
            : new DataEndpointReadRequest(contract.Endpoints.Single(endpoint => endpoint.Id == binding.EndpointId),
                AssetPath: asset.PhysicalName ?? asset.Name, Contract: contract);
        // RFC-0071 applies the contract's timezone and validates timestamps before filtering a linked window.
        if (binding.TemporalSemantics is null && !binding.ScanEntireSource
            && input.Endpoint.Location is ConnectionLocation && binding.EndTimestampField is { } endTimestamp)
        {
            input = input with
            {
                TimestampWindow = new(endTimestamp, request.Window.Start, request.Window.End, [binding.TimestampField, endTimestamp])
            };
        }
        return ValueTask.FromResult<SlaObservationSnapshot?>(new(request.SnapshotId, request.ObservationTime,
            request.Window, Complete: true, ReadAsync(input, request, cancellationToken)));
    }

    public static bool TryParseInstant(string text, out DateTimeOffset value)
    {
        value = default;
        return (text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-'))
            && DateTimeOffset.TryParseExact(text, InstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> ReadAsync(DataEndpointReadRequest input,
        SlaObservationRequest request, [EnumeratorCancellation] CancellationToken token)
    {
        await using var scan = ScanAsync(input, request, token).GetAsyncEnumerator(token);
        while (await MoveNextAsync(scan).ConfigureAwait(false))
            yield return scan.Current;
    }

    private async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> ScanAsync(DataEndpointReadRequest input,
        SlaObservationRequest request, [EnumeratorCancellation] CancellationToken token)
    {
        var inputs = input.Endpoint.Location is PathLocation { Paths.Count: > 1 } location
            ? location.Paths.Select(path => input with { Endpoint = input.Endpoint with { Location = new PathLocation([path]) } })
            : [input];
        var rows = 0L;
        foreach (var partition in inputs)
        {
            using var reader = await readers.OpenAsync(partition, token).ConfigureAwait(false);
            var hasRow = await NextAsync(reader, token).ConfigureAwait(false);
            var names = (reader as IOriginalColumnNames)?.OriginalColumnNames
                ?? Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            var timestampOrdinal = ResolveColumn(names, request.Binding.TimestampField);
            var windowOrdinal = request.Binding.EndTimestampField is { } deliveryColumn
                ? ResolveColumn(names, deliveryColumn) : timestampOrdinal;

            while (hasRow)
            {
                token.ThrowIfCancellationRequested();
                if (rows++ == maxRows)
                    throw new IncompleteRuleInputException("ROW_BUDGET");

                if (ReadObservation(reader, timestampOrdinal, windowOrdinal, partition, request) is { } row)
                    yield return row;
                hasRow = await NextAsync(reader, token).ConfigureAwait(false);
            }
        }
    }

    private static IReadOnlyDictionary<string, object?>? ReadObservation(IDataReader reader, int timestampOrdinal,
        int windowOrdinal, DataEndpointReadRequest partition, SlaObservationRequest request)
    {
        var database = partition.Endpoint.Location is ConnectionLocation;
        var column = request.Binding.TimestampField;
        var deliveryColumn = request.Binding.EndTimestampField;
        if (request.Binding.TemporalSemantics is { } semantics && request.Binding.ScanEntireSource)
            return ReadDeclaredObservation(reader, timestampOrdinal, windowOrdinal, partition, request.Binding, semantics);

        var timestamp = request.ResolveTimestamp(ParseTimestamp(reader.GetValue(windowOrdinal), database),
            endTimestamp: deliveryColumn is not null);
        if (!IncludesTimestamp(timestamp, partition, request, deliveryColumn is not null)) return null;

        return deliveryColumn is null
            ? new Dictionary<string, object?>(StringComparer.Ordinal) { [column] = timestamp }
            : new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [deliveryColumn] = timestamp,
                [column] = ParseTimestamp(reader.GetValue(timestampOrdinal), database)
            };
    }

    private static bool IncludesTimestamp(DateTimeOffset timestamp, DataEndpointReadRequest partition,
        SlaObservationRequest request, bool delivery)
    {
        if (!delivery && timestamp > request.Window.End)
            throw new IncompleteRuleInputException("SLA_OUT_OF_WINDOW_TIMESTAMP");
        return partition.TimestampWindow is not null || (timestamp >= request.Window.Start
            && (!delivery || timestamp < request.Window.End));
    }

    private static IReadOnlyDictionary<string, object?> ReadDeclaredObservation(IDataReader reader, int timestampOrdinal,
        int windowOrdinal, DataEndpointReadRequest partition, SlaEvaluationBinding binding, SlaTemporalSemantics semantics)
    {
        var database = partition.Endpoint.Location is ConnectionLocation;
        var delimited = partition.Endpoint.Format?.Name is "csv" or "tsv" or "psv";
        var observation = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [binding.TimestampField] = ParseDeclaredValue(reader.GetValue(timestampOrdinal), database, delimited, semantics.EventTime?.IsDate == true)
        };
        if (binding.EndTimestampField is { } deliveryColumn)
            observation[deliveryColumn] = ParseDeclaredValue(reader.GetValue(windowOrdinal), database, delimited, date: false);
        return observation;
    }

    private static int ResolveColumn(IReadOnlyList<string> names, string column)
    {
        var matches = Enumerable.Range(0, names.Count).Where(index => names[index] == column).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new IncompleteRuleInputException("SLA_TIMESTAMP_COLUMN_UNAVAILABLE");
    }

    private static async ValueTask<bool> MoveNextAsync(IAsyncEnumerator<IReadOnlyDictionary<string, object?>> scan)
    {
        try { return await scan.MoveNextAsync().ConfigureAwait(false); }
        catch (NotSupportedException) { throw new IncompleteRuleInputException("SLA_SOURCE_UNSUPPORTED"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or HttpRequestException
            or DbException or FormatException or ContractOperationException or DatabaseConnectionException)
        {
            throw new IncompleteRuleInputException("SLA_OBSERVATION_READ_FAILED");
        }
    }

    private static object? ParseDeclaredValue(object? value, bool database, bool delimited, bool date)
    {
        if (value is not string text) return value;
        if (delimited && text.Length == 0) return null;
        if (!date) return ParseTimestamp(text, database) ?? text;
        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day : value;
    }

    private static object? ParseTimestamp(object? value, bool database)
    {
        if (value is not string text) return value;
        if (database && text.Length > 10 && text[10] == ' ')
            text = text[..10] + 'T' + text[11..];
        if (TryParseInstant(text, out var instant)) return instant;
        if (DateTime.TryParseExact(text, LocalFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) return local;
        return null;
    }

    private static async ValueTask<bool> NextAsync(IDataReader reader, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return reader is DbDataReader asyncReader ? await asyncReader.ReadAsync(token).ConfigureAwait(false) : reader.Read();
    }
}
