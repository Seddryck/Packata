using DubUrl.Authentication;
using Packata.Application;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Database;
using Packata.ResourceReaders;
using InferenceSelection = Packata.Application.ContractInferenceService.InferenceSelection;

namespace Packata.Cli;

/// <summary>Adapts command options and invocation-owned resource access to application inference.</summary>
internal static class InferenceService
{
    private static readonly IReadOnlyDictionary<string, InferenceOptions> OptionNames = new Dictionary<string, InferenceOptions>
    {
        ["--maximum-records"] = InferenceOptions.MaximumRecords, ["--maximum-bytes"] = InferenceOptions.MaximumBytes,
        ["--culture"] = InferenceOptions.Culture, ["--header"] = InferenceOptions.Header,
        ["--no-dialect-inference"] = InferenceOptions.DialectInference,
        ["--sheet-name"] = InferenceOptions.SheetName, ["--sheet-number"] = InferenceOptions.SheetNumber
    };

    internal static Task<InferenceSelection> InferFileAsync(ContractDocument document, DataAsset asset,
        DataEndpoint endpoint, InferSettings settings, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        InferFileAsync(Input(document), asset, endpoint, settings, arguments, cancellationToken);

    internal static async Task<InferenceSelection> InferFileAsync(InferenceInput input, DataAsset asset,
        DataEndpoint endpoint, InferSettings settings, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await ContractInferenceService.InferFileAsync(input, asset, endpoint,
                Options(settings, arguments), cancellationToken).ConfigureAwait(false);
        }
        catch (UnsupportedInferenceOptionsException error)
        {
            var names = OptionNames.Where(pair => error.Options.HasFlag(pair.Value)).Select(pair => pair.Key);
            throw new NotSupportedException($"Options {string.Join(", ", names)} do not apply to this resource format.");
        }
    }

    internal static Task<InferenceSelection> InferDatabaseAsync(ContractDocument document, DataAsset asset,
        DataEndpoint endpoint, InferSettings settings, IReadOnlyDictionary<string, DatabaseRuntimeOptions> tokenOverrides,
        CancellationToken cancellationToken) =>
        InferDatabaseAsync(document.Contract, asset, endpoint, Path.GetDirectoryName(document.SourcePath) ?? "",
            settings, tokenOverrides, cancellationToken);

    internal static async Task<InferenceSelection> InferDatabaseAsync(DataContract contract, DataAsset asset,
        DataEndpoint endpoint, string rootPath, InferSettings settings,
        IReadOnlyDictionary<string, DatabaseRuntimeOptions> tokenOverrides, CancellationToken cancellationToken)
    {
        var direct = settings.Table is not null;
        var connectionEnvironment = direct
            ? [$"{endpoint.Id}={settings.ConnectionEnvironment.Single()}"]
            : settings.ConnectionEnvironment;
        using var database = new CliDatabase(new CliConfiguration(), rootPath,
            contract.Endpoints, settings.Connectors, connectionEnvironment, tokenOverrides: tokenOverrides);
        try
        {
            var connection = await database.ResolveAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return await ContractInferenceService.InferDatabaseAsync(contract, asset, endpoint, connection,
                omitConnectionLocation: !direct && database.HasOverride(endpoint.Id), matchObjectQualifiers: direct,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (ContractAssetSelectionException error) when (direct)
        {
            throw new CliException(error.Ambiguous
                ? "The database object is ambiguous. Supply its catalog or schema."
                : "The database object was not found. Check its name, qualifiers and discovery permissions.");
        }
        catch (ConnectionAuthenticationException error)
        {
            var failure = DubUrlConnectionService.TokenAuthenticationFailure(error);
            throw new CliException(failure.Code + ": " + failure.Message);
        }
        catch (DatabaseConnectionException error)
        {
            if (!error.Code.StartsWith("connector-", StringComparison.Ordinal))
                throw new CliException(error.Code + ": " + error.Message);
            throw new CliException(error.Code + ": " + error.Message +
                " Use 'packata connector list', '--connector SCHEME=ID', or 'packata config list' to check acquisition settings. Downloads require a distribution catalog with archive URLs and hashes; configure one with 'packata config set connectors.catalog <path>'.");
        }
        catch (CliException) { throw; }
        catch { throw new CliException("Database inference failed. Check connectivity, permissions, connector compatibility and runtime credentials."); }
    }

    internal static InferenceInput Input(ContractDocument document) => new(document.Contract, new Streams(document));
    internal static InferenceInput DirectFileInput(DataContract contract) => new(contract, new DirectFileStreams());

    private sealed class DirectFileStreams : IInferenceStreamSource
    {
        public ValueTask<Stream> OpenAsync(DataAsset asset, DataEndpoint endpoint, long stagingMaximumBytes,
            long? workbookMaximumBytes, CancellationToken cancellationToken) =>
            new ResourceAcquisition(new DefaultEndpointStreamResolver(), new DataFormatResolver().Resolve(endpoint),
                stagingMaximumBytes, workbookMaximumBytes).OpenAsync(((PathLocation)endpoint.Location).Paths.Single(), cancellationToken);
    }
    internal static ContractInferenceOptions Options(InferSettings settings, IReadOnlyList<string>? arguments = null) => new()
    {
        SuppliedOptions = OptionNames.Where(pair => arguments?.Any(argument => argument == pair.Key
            || argument.StartsWith(pair.Key + "=", StringComparison.Ordinal)) == true)
            .Aggregate(InferenceOptions.None, (options, pair) => options | pair.Value),
        MaximumRecords = settings.MaximumRecords, MaximumBytes = settings.MaximumBytes,
        Header = settings.Header, Culture = settings.Culture, NoDialectInference = settings.NoDialectInference,
        SheetName = settings.SheetName, SheetNumber = settings.SheetNumber, StagingMaximumBytes = settings.StagingMaximumBytes
    };
    internal static DataAsset SelectAsset(DataContract contract, string assetId) => ContractInferenceService.SelectAsset(contract, assetId);
    internal static DataEndpoint SelectEndpoint(DataContract contract, DataAsset asset) => ContractInferenceService.SelectEndpoint(contract, asset);

    private sealed class Streams(ContractDocument document) : IInferenceStreamSource
    {
        public ValueTask<Stream> OpenAsync(DataAsset asset, DataEndpoint endpoint, long stagingMaximumBytes,
            long? workbookMaximumBytes, CancellationToken cancellationToken) =>
            document.OpenAssetStreamAsync(asset, endpoint, cancellationToken, stagingMaximumBytes, workbookMaximumBytes);
    }
}
