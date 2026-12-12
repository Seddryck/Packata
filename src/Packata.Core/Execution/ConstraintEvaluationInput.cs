using System.Collections.Concurrent;
using System.Data.Common;
using Packata.Core.Contracts;
using Packata.Core.Reading;

namespace Packata.Core.Execution;

/// <summary>One explicitly bound raw input and its observed field prerequisites, keyed by logical field name.</summary>
public sealed record ConstraintInput(DataAsset Asset, string Source, IReadOnlyDictionary<string, string> Columns,
    IRuleDataSource? Data, string? EndpointId = null, string? DiagnosticCode = null, bool ReadError = false, IReadOnlySet<string>? AmbiguousFields = null);

/// <summary>Result of declaration and observed-structure checks for one relationship.</summary>
public sealed record ConstraintRelationshipPrerequisite(string AssetId, int RelationshipIndex, string? DiagnosticCode = null);

/// <summary>Per-run scan state shared by constraint plans. Create a fresh instance for each execution.</summary>
public sealed class ConstraintEvaluationInput
{
    private readonly ConcurrentDictionary<(ConstraintInput Input, BoundRuleScope? Scope), Lazy<Task<ConstraintScan>>> _scans = new();

    internal async ValueTask<ConstraintScan> ScanAsync(ConstraintInput input, RuleLimits limits, CancellationToken token,
        BoundRuleScope? scope = null)
    {
        var key = (input, scope);
        var scan = _scans.GetOrAdd(key, binding => new(() => ReadAsync(binding.Input, limits, binding.Scope, token)));
        try
        {
            return await scan.Value.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The shared scan was interrupted. Never reuse a partial snapshot.
            if (scan.Value.IsCanceled) _scans.TryRemove(new(key, scan));
            token.ThrowIfCancellationRequested();
            throw new IncompleteRuleInputException("TIME_BUDGET");
        }
    }

    private static async Task<ConstraintScan> ReadAsync(ConstraintInput input, RuleLimits limits, BoundRuleScope? scope, CancellationToken token)
    {
        if (input.ReadError) throw new IOException("The input could not be inspected.");
        if (input.DiagnosticCode is { } diagnostic) throw new IncompleteRuleInputException(diagnostic);
        if (input.Data is null) throw new IncompleteRuleInputException("RAW_INPUT_UNAVAILABLE");
        using var reader = await OpenAsync(input, scope, token).ConfigureAwait(false);
        var fields = input.Asset.Schema!.Fields.Where(field => input.Columns.ContainsKey(field.Name)).ToArray();
        var parsers = fields.Select(field => new ConstraintValueParser(input.Asset.Schema!, field)).ToArray();
        var rows = new List<ConstraintCell[]>();
        var hasRow = await NextAsync(reader, token).ConfigureAwait(false);
        var ordinals = FindOrdinals(input, fields, reader);
        while (hasRow)
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count >= limits.MaxRows)
                return new(fields, rows, "ROW_BUDGET");
            var cells = new ConstraintCell[ordinals.Length];
            for (var i = 0; i < ordinals.Length; i++)
                cells[i] = parsers[i].Parse(reader is IRawDataRecord raw ? raw.GetRawValue(ordinals[i]) : reader.GetValue(ordinals[i]));
            rows.Add(cells);
            hasRow = await NextAsync(reader, token).ConfigureAwait(false);
        }

        return new(fields, rows, input.Data.IsComplete ? null : "RAW_INPUT_INCOMPLETE");
    }

    private static async ValueTask<System.Data.IDataReader> OpenAsync(ConstraintInput input, BoundRuleScope? scope, CancellationToken token)
    {
        var target = new QualityTarget(input.Asset.Id);
        try
        {
            if (scope is null)
                return await input.Data!.OpenAsync(target, input.EndpointId, token).ConfigureAwait(false);
            if (input.Data is IScopedRuleDataSource scoped)
                return await scoped.OpenScopedAsync(target, input.EndpointId, scope, token).ConfigureAwait(false);
            throw new NotSupportedException();
        }
        catch (NotSupportedException)
        {
            throw new IncompleteRuleInputException(scope is null ? "RAW_INPUT_UNSUPPORTED" : "SCOPE_READER_UNSUPPORTED");
        }
    }

    private static async ValueTask<bool> NextAsync(System.Data.IDataReader reader, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return reader is DbDataReader asyncReader ? await asyncReader.ReadAsync(token).ConfigureAwait(false) : reader.Read();
    }

    private static int[] FindOrdinals(ConstraintInput input, IEnumerable<DataField> fields, System.Data.IDataRecord reader)
    {
        var columns = (reader as IOriginalColumnNames)?.OriginalColumnNames
            ?? Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        var names = Enumerable.Range(0, columns.Count).ToLookup(ordinal => columns[ordinal], StringComparer.Ordinal);
        return fields.Select(field =>
        {
            var matches = names[input.Columns[field.Name]].ToArray();
            if (matches.Length != 1) throw new IncompleteRuleInputException("RAW_COLUMN_BINDING_CHANGED");
            return matches[0];
        }).ToArray();
    }
}

internal sealed class ConstraintScan(DataField[] fields, IReadOnlyList<ConstraintCell[]> rows, string? diagnosticCode)
{
    public IReadOnlyList<ConstraintCell[]> Rows { get; } = rows;
    public string? DiagnosticCode { get; } = diagnosticCode;
    public int Ordinal(string field) => Array.FindIndex(fields, candidate => candidate.Name == field);
}
