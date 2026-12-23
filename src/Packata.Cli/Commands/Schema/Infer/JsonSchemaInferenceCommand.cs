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
        ValidateOptions(settings, arguments);
        var sourcePath = settings.Source!;
        if (ContractSource.IsArchive(sourcePath))
            throw new NotSupportedException("Supply a standalone JSON Schema document outside an archive.");

        var result = await InferAsync(settings, sourcePath, token).ConfigureAwait(false);
        if (result.IsSuccessful)
            InferencePresenter.WriteFields(result.Contract.Assets.Single(), sourcePath, showRequired: true);
        InferencePresenter.WriteDiagnostics(result);
        if (!result.IsSuccessful) return 1;

        if (settings.Output is { } output) return WriteDraft(settings, result.Contract.Assets.Single(), output, token);
        return 0;
    }
    private static void ValidateOptions(InferSettings settings, IReadOnlyList<string> arguments)
    {
        if (InferenceService.Options(settings, arguments).SuppliedOptions != InferenceOptions.None
            || settings.ConnectionEnvironment.Length > 0 || settings.AccessTokenFileEnvironment.Length > 0
            || settings.Connectors.Length > 0
            || arguments.Any(argument => argument == "--staging-maximum-bytes"
                || argument.StartsWith("--staging-maximum-bytes=", StringComparison.Ordinal)))
            throw new NotSupportedException("Sampling, staging, and database options do not apply to JSON Schema inference.");
    }

    private static async Task<DataContractInferenceResult> InferAsync(InferSettings settings, string sourcePath, CancellationToken token)
    {
        DataContractInferenceResult result;
        if (settings.InputFormat == "linkml")
        {
            var path = Path.GetFullPath(sourcePath);
            using var input = File.OpenRead(path);
            var model = Packata.LinkML.LinkMLSerializer.Deserialize(input, path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? Packata.LinkML.LinkMLSerializationFormat.Json : Packata.LinkML.LinkMLSerializationFormat.Yaml);
            result = LinkMLInference.Infer(model, new Uri(path), settings.ClassName, settings.Asset, strict: !settings.AllowLoss, cancellationToken: token);
        }
        else
        {
            using var source = await ContractSource.LoadAsync(sourcePath, settings.InputFormat, token, rawOnly: true).ConfigureAwait(false);
            using var json = JsonDocument.Parse(source.OriginalText);
            result = JsonSchemaInference.Infer(json.RootElement, settings.Asset ?? "dataset", token);
        }
        return result;
    }

    private static int WriteDraft(InferSettings settings, DataAsset asset, string output, CancellationToken token)
    {
        var format = settings.OutputFormat!;
        if (settings.InputFormat == "linkml")
        {
            var draft = InferredDescriptorDraft.Create(asset, format, !settings.AllowLoss, new CliConfiguration().MappingOptions(), token);
            foreach (var diagnostic in draft.Diagnostics)
                InferencePresenter.WriteDiagnostic(diagnostic.Severity.ToString(), diagnostic.Code, diagnostic.Message, null);
            if (!draft.IsSuccessful) return 1;
            var draftTarget = Path.GetFullPath(output);
            ContractDocumentWriter.WriteBytes(draftTarget, Encoding.UTF8.GetBytes(draft.RequireValue()), token);
            AnsiConsole.MarkupLine($"[green]Written:[/] {Markup.Escape(draftTarget)}");
            return 0;
        }
        var (content, warnings) = InferredDescriptorWriter.Create(asset, format);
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
        return 0;
    }
}
