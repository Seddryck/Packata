using Packata.Application;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.LinkML;

namespace Packata.Cli;

internal static class ModelConformanceCommand
{
    internal static async Task<int> RunAsync(ValidateSettings settings, CancellationToken token)
    {
        try
        {
            using var source = await ContractDocument.LoadAsync(settings.Source, settings.InputFormat, token).ConfigureAwait(false);
            var selected = ValidationLayers.None;
            if (settings.Schema) selected |= ValidationLayers.Schema;
            if (settings.Semantic) selected |= ValidationLayers.Semantic;
            if (selected == ValidationLayers.None) selected = DescriptorValidation.DefaultLayers;
            var validation = DescriptorValidation.Validate(source.OriginalText, settings.InputFormat, selected, source.Source?.BaseUri, token, new CliConfiguration().MappingOptions(), settings.SchemaRevision);
            if (!validation.Valid) return await ValidateCommand.RunValidationAsync(settings.Source, settings.OutputFormat, settings.Output, selected, () => Task.FromResult(validation)).ConfigureAwait(false);
            var modelPath = Path.GetFullPath(settings.Model!);
            using var input = File.OpenRead(modelPath);
            var model = LinkMLSerializer.Deserialize(input, modelPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? LinkMLSerializationFormat.Json : LinkMLSerializationFormat.Yaml);
            var bindings = CreateBindings(settings, source.Contract);
            var report = LinkMLConformance.Evaluate(source.Contract, model, new Uri(modelPath), bindings,
                new(settings.AllowUnitConversion), token);
            WriteReport(settings, report);
            return report.Status == ModelConformanceStatus.Conformant ? ExitCodes.Success : ExitCodes.InvalidDocument;
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(exception));
            return CommandOutput.FailureExitCode(exception);
        }
    }
    private static Dictionary<string, LinkMLClassBinding> CreateBindings(ValidateSettings settings, DataContract contract)
    {
        var bindings = new Dictionary<string, LinkMLClassBinding>(StringComparer.Ordinal);
        if (settings.ModelClass is { } className)
        {
            var selectedAsset = settings.ModelAsset ?? (contract.Assets.Count == 1 ? contract.Assets[0].Id
                : throw new ArgumentException("Multiple assets require --model-asset for explicit class binding."));
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in settings.ModelFields)
            {
                var parts = pair.Split('=', 2);
                if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace) || !fields.TryAdd(parts[0], parts[1]))
                    throw new ArgumentException("Model fields must be unique FIELD=SLOT bindings.");
            }
            bindings.Add(selectedAsset, new(className, fields, settings.ModelSlots.Length == 0 ? null : settings.ModelSlots));
        }
        return bindings;
    }

    private static void WriteReport(ValidateSettings settings, LinkMLConformanceReport report)
    {
        using var output = new OutputDestination(settings.Output);
        if (settings.OutputFormat == "json")
        {
            CommandOutput.Json(CommandOutput.RedactedJson(report), output.Writer);
        }
        else
        {
            output.Writer.WriteLine($"Reference model conformance: {report.Status}");
            foreach (var finding in report.Findings)
                output.Writer.WriteLine($"{finding.Status} {finding.Code} {finding.ContractPath} -> {finding.ReferencePath}: {finding.Explanation}");
            foreach (var diagnostic in report.Diagnostics)
                output.Writer.WriteLine($"{diagnostic.Severity} {diagnostic.Code} {diagnostic.SourcePath}: {diagnostic.Message}");
        }
        output.Commit();
    }
}
