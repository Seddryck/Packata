using System.Text;
using Packata.Application;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Spectre.Console;
using InferenceSelection = Packata.Application.ContractInferenceService.InferenceSelection;

namespace Packata.Cli;

internal static class DirectInferenceCommand
{
    public static Task<int> RunAsync(InferSettings settings, IReadOnlyList<string> arguments, CancellationToken token) =>
        settings.File is { } file
            ? RunFileAsync(ResolveFile(file), settings, arguments, token)
            : RunDatabaseAsync(settings, token);

    private static async Task<int> RunFileAsync(Uri source, InferSettings settings, IReadOnlyList<string> arguments,
        CancellationToken token)
    {
        var endpoint = new DataEndpoint("source", null, EndpointKind.File, null,
            new PathLocation([source.AbsoluteUri]), new DataFormat(settings.FileFormat));
        var (contract, asset) = CreateInput(settings.Asset, endpoint, AssetKind.File, null);
        var inference = await InferenceService.InferFileAsync(InferenceService.DirectFileInput(contract), asset,
            endpoint, settings, arguments, token).ConfigureAwait(false);
        InferencePresenter.Write([], inference.Result, inference.Asset, inference.Endpoint);
        return Complete(inference, source, settings, token);
    }

    private static async Task<int> RunDatabaseAsync(InferSettings settings, CancellationToken token)
    {
        var endpoint = new DataEndpoint("source", null, EndpointKind.Database, null,
            new ConnectionLocation("database", Namespace: settings.Schema, Catalog: settings.Catalog));
        var (contract, asset) = CreateInput(settings.Asset, endpoint, AssetKind.Table, settings.Table);
        InferenceSelection inference;
        try
        {
            var tokenOverrides = CliDatabase.ResolveTokenOverrides(contract.Endpoints, settings.AccessTokenFileEnvironment);
            inference = await InferenceService.InferDatabaseAsync(contract, asset, endpoint, Directory.GetCurrentDirectory(),
                settings, tokenOverrides, token).ConfigureAwait(false);
            inference = inference with { Asset = inference.Asset with { Id = asset.Id, Name = asset.Name } };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return CliOutput.Error(error);
        }

        WriteDatabasePreview(inference);
        return Complete(inference, null, settings, token);
    }

    private static (DataContract Contract, DataAsset Asset) CreateInput(string? assetId, DataEndpoint endpoint,
        AssetKind kind, string? physicalName)
    {
        var id = assetId ?? "dataset";
        var asset = new DataAsset(id, id, physicalName, null, kind, null, [new EndpointBinding(endpoint.Id)]);
        var contract = new DataContract(new ContractIdentity(id, id), new ContractMetadata(), [asset], [endpoint], new ContractGovernance());
        return (contract, asset);
    }

    private static int Complete(InferenceSelection inference, Uri? source, InferSettings settings, CancellationToken token)
    {
        if (!inference.Result.IsSuccessful) return 1;
        return settings.Output is null ? 0 : WriteDescriptor(inference, source, settings.Output, settings.OutputFormat, token);
    }

    private static void WriteDatabasePreview(InferenceSelection inference)
    {
        // Provider diagnostic prose may include connection details. Keep its severity and code.
        var result = inference.Result with
        {
            Diagnostics = inference.Result.Diagnostics.Select(item => item with
            {
                Message = "Database metadata discovery reported a diagnostic. Check permissions and connector support."
            }).ToArray()
        };
        InferencePresenter.Write([], result, inference.Asset, inference.Endpoint, "connection from --connection-env");
    }

    private static int WriteDescriptor(InferenceSelection inference, Uri? source, string output,
        string? outputFormat, CancellationToken token)
    {
        var target = Path.GetFullPath(output);
        var warnings = new List<string>();
        var format = outputFormat ?? throw new InvalidOperationException("Output format is required.");
        var binding = source is null
            ? DirectInferenceBinding.ForDatabase(inference.Asset, inference.Endpoint, target, warnings)
            : DirectInferenceBinding.ForFile(source, inference.Endpoint, target, format, warnings);
        var inferredAsset = inference.Asset;
        if (inference.Endpoint.Format?.Name == "csv" && inferredAsset.Schema is { } schema)
            inferredAsset = inferredAsset with { Schema = schema with { Fields = schema.Fields.Select(field => field with { Nullable = !field.Required }).ToArray() } };
        var (content, fieldWarnings) = InferredDescriptorWriter.Create(inferredAsset, format, binding);
        foreach (var warning in warnings.Concat(fieldWarnings))
            InferencePresenter.WriteDiagnostic("Warning", "INF001", warning, null);
        var validation = DescriptorValidation.Validate(content, format, DescriptorValidation.DefaultLayers,
            new Uri(target), token, new CliConfiguration().MappingOptions());
        if (!validation.Valid)
        {
            foreach (var diagnostic in validation.Diagnostics)
            {
                InferencePresenter.WriteDiagnostic(diagnostic.Severity.ToString(), diagnostic.Code,
                    $"{diagnostic.SourcePath}: {diagnostic.Message}", null);
            }
            return 1;
        }

        ContractDocumentWriter.WriteBytes(target, Encoding.UTF8.GetBytes(content), token);
        AnsiConsole.MarkupLine($"[green]Written:[/] {Markup.Escape(target)}");
        return 0;
    }

    private static Uri ResolveFile(string source)
    {
        var uri = Uri.TryCreate(source, UriKind.Absolute, out var absolute) ? absolute : new Uri(Path.GetFullPath(source));
        return uri.Scheme is "file" or "http" or "https" ? uri
            : throw new NotSupportedException("--file requires a local path, file URI, or HTTP(S) URL.");
    }
}
