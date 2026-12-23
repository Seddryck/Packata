using Packata.Core.Contracts;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class InferCommand : AsyncCommand<InferSettings>
{
    public override async Task<int> ExecuteAsync(
        CommandContext context,
        InferSettings settings,
        CancellationToken cancellationToken)
    {
        var databaseOperation = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (settings.IsDirect)
                return await DirectInferenceCommand.RunAsync(settings, context.Arguments, cancellationToken).ConfigureAwait(false);
            if (settings.InputFormat is "json-schema" or "linkml")
                return await JsonSchemaInferenceCommand.RunAsync(settings, context.Arguments, cancellationToken).ConfigureAwait(false);

            ValidateWriteSource(settings);
            using var document = await ContractDocument.LoadAsync(settings.Source!, settings.InputFormat, cancellationToken).ConfigureAwait(false);
            var outputDocument = settings.Output is null ? document : StandaloneInferenceOutput.Prepare(document);
            CliDatabase.ResolveOverrides(document.Contract.Endpoints, settings.ConnectionEnvironment);
            var tokenOverrides = CliDatabase.ResolveTokenOverrides(document.Contract.Endpoints, settings.AccessTokenFileEnvironment);
            CliDatabase.ParsePairs(settings.Connectors, "--connector");
            var asset = InferenceService.SelectAsset(document.Contract, settings.Asset!);
            var endpoint = InferenceService.SelectEndpoint(document.Contract, asset);
            databaseOperation = endpoint.Kind == EndpointKind.Database;
            var inference = endpoint.Kind switch
            {
                EndpointKind.File => await InferenceService.InferFileAsync(document, asset, endpoint, settings,
                    context.Arguments, cancellationToken).ConfigureAwait(false),
                EndpointKind.Database => await InferenceService.InferDatabaseAsync(
                    document, asset, endpoint, settings, tokenOverrides, cancellationToken).ConfigureAwait(false),
                _ => throw new NotSupportedException(
                    $"Asset '{asset.Id}' is not bound to a supported file or database endpoint.")
            };

            InferencePresenter.Write(document.MappingDiagnostics, inference.Result,
                inference.Asset, inference.Endpoint);

            if (!inference.Result.IsSuccessful) return 1;

            WriteOutput(outputDocument, asset, endpoint, inference, settings, cancellationToken);
            return 0;
        }
        catch (OperationCanceledException)
        {
            AnsiConsole.MarkupLine("[yellow]Inference was cancelled.[/]");
            return 2;
        }
        catch (Exception exception)
        {
            if (databaseOperation) return CliOutput.Error(exception);
            AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(InferencePresenter.SafeText(exception.Message))}");
            return 1;
        }
    }

    private static void ValidateWriteSource(InferSettings settings)
    {
        if (!settings.Write) return;
        var remote = Uri.TryCreate(settings.Source, UriKind.Absolute, out var uri) && !uri.IsFile;
        if (ContractSource.IsArchive(settings.Source!) || remote)
            throw new NotSupportedException("--write requires an ordinary local descriptor; remote descriptors and archives cannot be replaced.");
    }

    private static void WriteOutput(ContractDocument document, DataAsset asset, DataEndpoint endpoint,
        Packata.Application.ContractInferenceService.InferenceSelection inference, InferSettings settings, CancellationToken cancellationToken)
    {
        if (!settings.Write && settings.Output is null) return;
        var update = ContractDocumentUpdater.Update(document, asset, endpoint, inference.Asset, inference.Endpoint, cancellationToken);
        foreach (var warning in update.Warnings)
            AnsiConsole.MarkupLine($"[yellow]Warning:[/] {Markup.Escape(warning)}");
        var target = settings.Write ? document.SourcePath : Path.GetFullPath(settings.Output ?? throw new InvalidOperationException("Output is required."));
        cancellationToken.ThrowIfCancellationRequested();
        ContractDocumentWriter.Write(target, update.Content, overwrite: settings.Write);
        AnsiConsole.MarkupLine($"[green]Written:[/] {Markup.Escape(target)}");
    }
}
