using System.Text;
using System.Text.Json;
using Packata.Application;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Spectre.Console;

namespace Packata.Cli;

internal static class JsonSchemaInferenceCommand
{
    public static async Task<int> RunAsync(InferSettings settings, IReadOnlyList<string> arguments, CancellationToken token)
    {
        if (InferenceService.Options(settings, arguments).SuppliedOptions != InferenceOptions.None
            || settings.ConnectionEnvironment.Length > 0 || settings.AccessTokenFileEnvironment.Length > 0
            || settings.Connectors.Length > 0
            || arguments.Any(argument => argument == "--staging-maximum-bytes"
                || argument.StartsWith("--staging-maximum-bytes=", StringComparison.Ordinal)))
            throw new NotSupportedException("Sampling, staging, and database options do not apply to JSON Schema inference.");
        var sourcePath = settings.Source!;
        if (ContractSource.IsArchive(sourcePath))
            throw new NotSupportedException("Supply a standalone JSON Schema document outside an archive.");

        using var source = await ContractSource.LoadAsync(sourcePath, settings.InputFormat, token, rawOnly: true).ConfigureAwait(false);
        using var json = JsonDocument.Parse(source.OriginalText);
        var result = JsonSchemaInference.Infer(json.RootElement, settings.Asset ?? "dataset", token);
        if (result.IsSuccessful)
            InferencePresenter.WriteFields(result.Contract.Assets.Single(), sourcePath, showRequired: true);
        InferencePresenter.WriteDiagnostics(result);
        if (!result.IsSuccessful) return 1;

        if (settings.Output is { } output)
        {
            var format = settings.OutputFormat!;
            var (content, warnings) = InferredDescriptorWriter.Create(result.Contract.Assets.Single(), format);
            foreach (var warning in warnings)
                InferencePresenter.WriteDiagnostic("Warning", "JSI003", warning, null);
            var validation = DescriptorValidation.Validate(content, format, DescriptorValidation.DefaultLayers,
                baseUri: null, cancellationToken: token, mappingOptions: new CliConfiguration().MappingOptions());
            if (!validation.Valid)
            {
                foreach (var diagnostic in validation.Diagnostics)
                {
                    InferencePresenter.WriteDiagnostic(diagnostic.Severity.ToString(), diagnostic.Code,
                        $"{diagnostic.SourcePath}: {diagnostic.Message}", null);
                }
                return 1;
            }
            var target = Path.GetFullPath(output);
            ContractDocumentWriter.WriteBytes(target, Encoding.UTF8.GetBytes(content), token);
            AnsiConsole.MarkupLine($"[green]Written:[/] {Markup.Escape(target)}");
        }
        return 0;
    }
}
