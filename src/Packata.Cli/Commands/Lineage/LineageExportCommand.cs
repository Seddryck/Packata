using System.Text;
using System.Text.Json;
using Packata.Core.Contracts;
using Packata.OpenLineage;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class LineageExportCommand : AsyncCommand<LineageExportSettings>
{
    private static readonly Uri Producer = new("https://github.com/Seddryck/Packata");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerOptions.Default) { WriteIndented = true };

    public override async Task<int> ExecuteAsync(CommandContext context, LineageExportSettings settings, CancellationToken cancellationToken)
    {
        if (!TryMapSourceDatasets(settings.SourceDatasets, out var sourceDatasets))
        {
            CommandOutput.Diagnostic(new("CLI_LINEAGE_OPTIONS", MappingSeverity.Error, "$",
                "Specify --source-dataset REFERENCE=NAME for each source, using each reference once."));
            return ExitCodes.Invocation;
        }

        try
        {
            using var source = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken).ConfigureAwait(false);
            var mapped = ContractSelection.Map(source, cancellationToken);
            // Mapper messages and paths may include raw descriptor values.
            foreach (var diagnostic in mapped.Diagnostics)
                CommandOutput.Diagnostic(new(diagnostic.Code, diagnostic.Severity, "$", "Check the contract and declared lineage."));
            if (!mapped.IsSuccessful) return ExitCodes.InvalidDocument;

            var asset = await ResolveAssetAsync(source, mapped.RequireValue(), settings.Asset, cancellationToken).ConfigureAwait(false);
            var result = OpenLineageExporter.Export(asset, new(
                new(settings.JobNamespace, settings.JobName),
                new(settings.DatasetNamespace, settings.OutputDataset),
                Producer,
                DateTimeOffset.UtcNow,
                input => sourceDatasets.TryGetValue(input.Reference, out var name) ? new(settings.DatasetNamespace, name) : null));
            foreach (var diagnostic in result.Diagnostics) CommandOutput.Diagnostic(diagnostic);
            if (!result.IsSuccessful) return ExitCodes.InvalidDocument;

            cancellationToken.ThrowIfCancellationRequested();
            var json = result.RequireValue().ToJsonString(JsonOptions) + Environment.NewLine;
            if (settings.Output is null) Console.Write(json);
            else ContractDocumentWriter.WriteBytes(settings.Output, Encoding.UTF8.GetBytes(json), cancellationToken);
            return ExitCodes.Success;
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(ExportFailure(exception));
            return CommandOutput.FailureExitCode(exception);
        }
    }

    private static MappingDiagnostic ExportFailure(Exception exception)
    {
        var failure = CommandOutput.Failure(exception);
        return exception is ContractOperationException or Packata.Application.ContractAssetSelectionException
            ? new(failure.Code, MappingSeverity.Error, "$", "Check the contract source, format and asset selection.")
            : failure;
    }

    private static async Task<DataAsset> ResolveAssetAsync(ContractSource source, DataContract contract, string assetId, CancellationToken cancellationToken)
    {
        var asset = ContractSelection.Asset(contract, assetId);
        if (!asset.Lineage.Any(lineage => lineage.UnitConversion is not null || FieldLineage.IsUnitConversionLogic(lineage.Logic))) return asset;
        var external = await Packata.Application.DataPreviewService.SelectExternalRequestAsync(source.ParsedDocument, asset,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var request = external?.Request ?? Packata.Application.DataPreviewService.SelectRequest(contract, asset);
        return request.DerivedCsv?.Asset ?? asset;
    }

    private static bool TryMapSourceDatasets(string[] mappings, out Dictionary<string, string> sources)
    {
        sources = new(StringComparer.Ordinal);
        foreach (var mapping in mappings)
        {
            var parts = mapping.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0 || !sources.TryAdd(parts[0], parts[1]))
                return false;
        }

        return sources.Count > 0;
    }
}
