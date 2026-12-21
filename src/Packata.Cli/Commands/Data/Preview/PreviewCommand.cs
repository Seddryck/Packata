using Packata.Application;
using Packata.Core.Contracts;
using Packata.ResourceReaders;
using Packata.ResourceReaders.Parquet;
using Packata.Storages;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class PreviewCommand : AsyncCommand<PreviewSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, PreviewSettings settings, CancellationToken cancellationToken)
    {
        DataEndpoint? endpoint = null;
        try
        {
            using var source = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken, retainArchive: true).ConfigureAwait(false);
            var mapped = ContractSelection.Map(source);
            foreach (var diagnostic in mapped.Diagnostics) CommandOutput.Diagnostic(diagnostic);
            if (!mapped.IsSuccessful) return ExitCodes.InvalidDocument;
            if (settings.Server is null) CliDatabase.ResolveOverrides(mapped.Value!.Endpoints, settings.ConnectionEnvironment);
            var tokenOverrides = CliDatabase.ResolveTokenOverrides(mapped.Value!.Endpoints, settings.Server is null ? settings.AccessTokenFileEnvironment : []);
            CliDatabase.ParsePairs(settings.Connectors, "--connector");
            var asset = ContractSelection.Asset(mapped.Value!, settings.Asset);
            if (settings.Server is null && mapped.Value!.Endpoints.Any(endpoint => endpoint.Kind == EndpointKind.Api && endpoint.Format?.Name is "ndjson" or "arrow"))
            {
                if (mapped.Value.Endpoints.All(endpoint => endpoint.Kind == EndpointKind.Api))
                    throw new HttpApiPreviewException("Select the API server with --server.");
            }
            var document = source.Archive is null ? source.ParsedDocument : source.ParsedDocument with { BaseUri = null };
            var external = settings.Server is null ? await DataPreviewService.SelectExternalRequestAsync(document, asset, cancellationToken: cancellationToken)
                .ConfigureAwait(false) : null;
            var request = settings.Server is { } server ? DataPreviewService.SelectApiRequest(mapped.Value!, asset, server, settings.ApiFormat) : external?.Request ?? PreviewService.Request(mapped.Value!, asset);
            var baseUri = external?.BaseUri ?? source.BaseUri;
            endpoint = request.Endpoint;
            using var database = endpoint.Kind == EndpointKind.Database
                ? new CliDatabase(new CliConfiguration(), baseUri.IsFile ? baseUri.LocalPath : string.Empty,
                    mapped.Value!.Endpoints, settings.Connectors, settings.ConnectionEnvironment, tokenOverrides: tokenOverrides) : null;
            var streams = source.Archive is null ? null
                : new PreviewService.ArchiveStreamResolver(source.Archive, source.ArchiveDescriptor!);
            var factory = database?.CreateReaders(baseUri, settings.DecodeCategories,
                settings.DecodeCategoriesLanguage, settings.DecodeCategoriesLabel)
                ?? PreviewService.CreateFactory(baseUri, streams: streams, decodeCategories: settings.DecodeCategories,
                    stagingMaximumBytes: settings.StagingMaximumBytes,
                    decodeCategoriesLanguage: settings.DecodeCategoriesLanguage, decodeCategoriesLabel: settings.DecodeCategoriesLabel);
            var api = CreateApiPreview(settings);
            var sample = await PreviewService.ReadAsync(factory, request,
                settings.Limit, settings.Columns, cancellationToken, api).ConfigureAwait(false);
            using var output = new OutputDestination(settings.Output);
            PreviewPresenter.Write(sample, settings.OutputFormat, output.Console, output.Writer);
            output.Commit();
            return ExitCodes.Success;
        }
        catch (DataPreviewSelectionException exception)
        {
            var failure = PreviewService.SelectionFailure(exception);
            CommandOutput.Diagnostic(failure.Diagnostic);
            return CommandOutput.FailureExitCode(failure);
        }
        catch (Exception exception)
        {
            CommandOutput.Diagnostic(PreviewFailure(exception, endpoint, settings.Asset));
            return CommandOutput.FailureExitCode(exception);
        }
    }

    private static HttpApiPreview? CreateApiPreview(PreviewSettings settings)
    {
        if (settings.Server is null) return null;
        if (settings.ApiTokenEnvironment is not { } variable) return new HttpApiPreview();
        var token = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(token))
            throw new HttpApiPreviewException("The selected API bearer token environment variable is empty or missing.");
        return new HttpApiPreview(configureRequest: request =>
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token));
    }

    private static MappingDiagnostic PreviewFailure(Exception exception, DataEndpoint? endpoint, string assetId)
    {
        var diagnostic = CommandOutput.Failure(exception);
        if (endpoint is not null && exception is not (OperationCanceledException or ContractOperationException))
            diagnostic = diagnostic with { Message = $"Unable to preview asset '{assetId}' at endpoint '{endpoint.Id}' (format '{endpoint.Format?.Name ?? "auto"}'). Check the reader provider, format, binding, and resource access." };
        return exception switch
        {
            HttpApiPreviewException api => diagnostic with { Message = api.Message },
            InlineJsonRowException row => diagnostic with
            { Message = $"Inline data is invalid at row {row.RowNumber}. Check the row shape, field count, and schema types." },
            StagingLimitExceededException staging => diagnostic with { Code = "CLI132", Message = staging.Message },
            ParquetRowReaderUnavailableException unavailable => diagnostic with { Message = unavailable.Message },
            CategoryDecodingNotSupportedException unsupported => diagnostic with { Message = unsupported.Message },
            CategoryTableDecodingException category => diagnostic with { Message = category.Message },
            CsvProjectionException projection => diagnostic with { Message = projection.Message },
            LocalFileGlobException glob => diagnostic with { Message = glob.Message },
            ReaderProviderUnavailableException unavailable => diagnostic with
            { Message = $"{diagnostic.Message} Required package: {unavailable.SuggestedPackage}; registration: {unavailable.RegistrationMethod}." },
            Packata.Database.DatabaseConnectionException connector when connector.Code.StartsWith("database-token-", StringComparison.Ordinal)
                => diagnostic with { Code = connector.Code, Message = connector.Message },
            Packata.Database.DatabaseConnectionException connector => diagnostic with
            { Code = connector.Code, Message = connector.Message + " Check 'packata connector list' and 'packata config list'." },
            CliException configuration => diagnostic with { Message = configuration.Message },
            _ => diagnostic
        };
    }
}
