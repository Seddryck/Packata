using Packata.Application;
using Packata.Core.Contracts;
using Packata.Application.Validation;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class ValidateCommand : AsyncCommand<ValidateSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ValidateSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Model is not null) return await ModelConformanceCommand.RunAsync(settings, cancellationToken).ConfigureAwait(false);
        var selected = ValidationLayers.None;
        if (settings.Schema) selected |= ValidationLayers.Schema;
        if (settings.Semantic) selected |= ValidationLayers.Semantic;
        if (selected == ValidationLayers.None) selected = DescriptorValidation.DefaultLayers;
        return await RunValidationAsync(settings.Source, settings.OutputFormat, settings.Output, selected, async () =>
        {
            using var document = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken, rawOnly: true).ConfigureAwait(false);
            var mappingOptions = new CliConfiguration().MappingOptions();
            return DescriptorValidation.Validate(document.OriginalText, settings.InputFormat, selected, document.BaseUri, cancellationToken, mappingOptions, settings.SchemaRevision);
        }).ConfigureAwait(false);
    }

    internal static async Task<int> RunValidationAsync(string source, string outputFormat, string? outputPath,
        ValidationLayers selected, Func<Task<DescriptorValidationReport>> validate, string documentLabel = "Contract")
    {
        IReadOnlyList<ValidationFinding> diagnostics;
        IReadOnlyList<LayerValidation> layers;
        DescriptorValidationReport? report = null;
        int exitCode;
        try
        {
            report = await validate().ConfigureAwait(false);
            diagnostics = report.Diagnostics;
            layers = report.Layers;
            exitCode = report.Valid ? ExitCodes.Success : ExitCodes.InvalidDocument;
        }
        catch (Exception exception)
        {
            var failure = CommandOutput.Failure(exception);
            diagnostics = [new(ValidationLayers.None, failure.Code, failure.Severity, failure.SourcePath, failure.Message)];
            layers = new[] { ValidationLayers.Schema, ValidationLayers.Semantic }.Where(layer => selected.HasFlag(layer))
                .Select(layer => new LayerValidation(layer, ValidationState.Skipped, "Source loading prerequisite failed.")).ToArray();
            exitCode = CommandOutput.FailureExitCode(exception);
        }

        try
        {
            Write(source, outputFormat, outputPath, exitCode == ExitCodes.Success, diagnostics, layers, report, documentLabel);
            return exitCode;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(exception));
            return ExitCodes.Io;
        }
    }

    private static void Write(string source, string outputFormat, string? outputPath, bool valid, IReadOnlyList<ValidationFinding> diagnostics,
        IReadOnlyList<LayerValidation> layers, DescriptorValidationReport? report, string documentLabel)
    {
        using var output = new OutputDestination(outputPath);
        if (outputFormat == "json")
            WriteJson(output.Writer, source, valid, diagnostics, layers, report);
        else
            WriteText(output.Writer, valid, diagnostics, layers, report, documentLabel);
        output.Commit();
    }

    private static void WriteJson(TextWriter writer, string source, bool valid, IReadOnlyList<ValidationFinding> diagnostics,
        IReadOnlyList<LayerValidation> layers, DescriptorValidationReport? report)
    {
        CommandOutput.Json(CommandOutput.RedactedJson(new
        {
            schemaVersion = 1, source, valid, profile = report?.Profile, baseProfile = report?.BaseProfile,
            extensions = report?.Extensions, officialSchemaValid = report?.OfficialSchemaValid,
            allowLegacySlaUnits = report?.AllowLegacySlaUnits, schemaRevision = report?.SchemaRevision, layers, diagnostics
        }), writer);
    }

    private static void WriteText(TextWriter writer, bool valid, IReadOnlyList<ValidationFinding> diagnostics,
        IReadOnlyList<LayerValidation> layers, DescriptorValidationReport? report, string documentLabel)
    {
        writer.WriteLine($"{documentLabel} is {(valid ? "valid" : "invalid")}.");
        if (report is not null) WriteProfile(writer, report);
        foreach (var layer in layers)
            writer.WriteLine($"{layer.Layer}: {layer.State}{(layer.Reason is null ? "" : " — " + layer.Reason)}");
        foreach (var diagnostic in diagnostics)
            CommandOutput.Diagnostic(new(diagnostic.Code, diagnostic.Severity, diagnostic.SourcePath, $"[{diagnostic.Layer}] {diagnostic.Message}"));
    }

    private static void WriteProfile(TextWriter writer, DescriptorValidationReport report)
    {
        if (report.Profile is { } profile) writer.WriteLine($"Profile: {profile.Label} ({profile.Uri})");
        WriteExtensions(writer, report);
        if (report.SchemaRevision is { } revision)
            writer.WriteLine($"Schema revision: {revision.Id} (SHA-256 {revision.Sha256})");
        if (report.OfficialSchemaValid is { } official) writer.WriteLine($"Official {(report.Format == "odps" ? "ODPS" : "ODCS")} schema: {(official ? "Passed" : "Failed")}");
        if (report.AllowLegacySlaUnits is { } legacy) writer.WriteLine($"SLA duration units: {(legacy ? "Allow unambiguous legacy aliases" : "Strict")}");
    }

    private static void WriteExtensions(TextWriter writer, DescriptorValidationReport report)
    {
        if (report is { Extensions.Count: > 0, BaseProfile: { } baseProfile })
        {
            writer.WriteLine($"Base profile: {baseProfile.Uri}");
            foreach (var extension in report.Extensions)
            {
                writer.WriteLine($"Extension: {extension.Uri}");
                if (extension.UpstreamRevision is { } upstreamRevision)
                    writer.WriteLine($"  {extension.Status}, upstream revision {upstreamRevision} ({extension.UpstreamUrl})");
            }
        }
    }
}
