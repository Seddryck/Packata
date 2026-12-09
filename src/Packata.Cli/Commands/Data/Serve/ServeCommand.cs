using System.Net;
using System.Text.Json;
using Packata.Application;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Http;
using Packata.Http.Arrow;
using Packata.ResourceReaders;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class ServeCommand : AsyncCommand<ServeSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ServeSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            return await RunAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ExitCodes.Success; }
        catch (ContractOperationException exception) when (exception.Diagnostic.Code == "CLI140")
        {
            CommandOutput.Diagnostic(exception.Diagnostic);
            return ExitCodes.Invocation;
        }
        catch (DataPreviewSelectionException exception) when (settings.PublishServer is not null)
        {
            CommandOutput.Diagnostic(ServePublication.Invalid(exception.Message).Diagnostic);
            return ExitCodes.Invocation;
        }
        catch (ArgumentException exception) when (exception.ParamName == nameof(AssetHttpOptions.DataPath))
        {
            CommandOutput.Diagnostic(ServePublication.Invalid(exception.Message).Diagnostic);
            return ExitCodes.Invocation;
        }
        catch (Exception exception)
        {
            // Connection strings and provider exception messages can contain secrets.
            await Console.Error.WriteLineAsync($"CLI140: Unable to start the asset HTTP service ({exception.GetType().Name}). Check contract selection, binding, address and reader configuration.")
                .ConfigureAwait(false);
            return ExitCodes.Invocation;
        }
    }

    private static async Task<int> RunAsync(ServeSettings settings, CancellationToken cancellationToken)
    {
        using var source = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken,
            retainArchive: true).ConfigureAwait(false);
        var publication = settings.PublishServer is { } serverName
            ? ServePublication.Select(source, serverName, settings.Assets.Length) : null;
        var mapped = publication?.MapSources(source, cancellationToken) ?? ContractSelection.Map(source, cancellationToken);
        foreach (var diagnostic in mapped.Diagnostics) CommandOutput.Diagnostic(diagnostic);
        if (!mapped.IsSuccessful) return ExitCodes.InvalidDocument;

        var contract = mapped.RequireValue();
        var (assets, baseUri) = await SelectAssetsAsync(source, contract, publication, settings, cancellationToken).ConfigureAwait(false);
        using var database = OpenDatabase(contract, assets, baseUri, settings);
        var readers = database?.CreateReaders(baseUri) ?? CreateFileReaders(source, baseUri, settings);
        var representations = CreateRepresentations(publication?.Format ?? settings.Formats);
        await using var host = await AssetHttpHost.StartAsync(assets, readers, representations,
            CreateHostOptions(settings, publication), cancellationToken).ConfigureAwait(false);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(host.Readiness, new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            .ConfigureAwait(false);
        await Console.Out.FlushAsync(cancellationToken).ConfigureAwait(false);
        await host.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
        return ExitCodes.Success;
    }

    private static async Task<(ServedAsset[] Assets, Uri BaseUri)> SelectAssetsAsync(ContractSource source,
        DataContract contract, ServePublication? publication, ServeSettings settings, CancellationToken cancellationToken)
    {
        var external = publication is null ? null : await DataPreviewService.SelectExternalRequestAsync(
            source.Archive is null ? source.ParsedDocument : source.ParsedDocument with { BaseUri = null },
            ContractSelection.Asset(contract, settings.Assets[0]), settings.Binding, cancellationToken).ConfigureAwait(false);
        var assets = settings.Assets.Select(id => new ServedAsset(contract, id, settings.Binding ?? 0,
            (sourceContract, asset, _) => external?.Request ?? DataPreviewService.SelectRequest(sourceContract, asset, settings.Binding))).ToArray();
        return (assets, external?.BaseUri ?? source.BaseUri);
    }

    private static CliDatabase? OpenDatabase(DataContract contract, ServedAsset[] assets, Uri baseUri, ServeSettings settings)
    {
        CliDatabase.ResolveOverrides(contract.Endpoints, settings.ConnectionEnvironment);
        var tokenOverrides = CliDatabase.ResolveTokenOverrides(contract.Endpoints, settings.AccessTokenFileEnvironment);
        CliDatabase.ParsePairs(settings.Connectors, "--connector");
        if (!assets.Any(asset => asset.Request.Endpoint.Kind == EndpointKind.Database)) return null;

        var root = baseUri.IsFile ? baseUri.LocalPath : string.Empty;
        return new CliDatabase(new CliConfiguration(), root, contract.Endpoints, settings.Connectors,
            settings.ConnectionEnvironment, tokenOverrides: tokenOverrides);
    }

    private static IDataEndpointReaderFactory CreateFileReaders(ContractSource source, Uri baseUri, ServeSettings settings)
    {
        var streams = source.Archive is null ? null
            : new PreviewService.ArchiveStreamResolver(source.Archive, source.ArchiveDescriptor
                ?? throw new InvalidOperationException("Missing archive descriptor."));
        return PreviewService.CreateFactory(baseUri, streams: streams, stagingMaximumBytes: settings.StagingMaximumBytes);
    }

    private static IAssetRepresentation[] CreateRepresentations(string formats)
        => formats.Split(',', StringSplitOptions.TrimEntries).Select(format => format switch
        {
            "ndjson" => (IAssetRepresentation)new NdjsonRepresentation(),
            "avro" => new AvroRepresentation(),
            "arrow" => new ArrowRepresentation(),
            _ => throw new ArgumentException("Unsupported representation.")
        }).ToArray();

    private static AssetHttpOptions CreateHostOptions(ServeSettings settings, ServePublication? publication) => new()
    {
        Address = settings.Address is { } address ? IPAddress.Parse(address) : publication?.Address ?? IPAddress.Loopback,
        Port = settings.Port ?? (publication?.Url is { IsLoopback: true } url ? url.Port : 0),
        DataPath = publication?.Url.AbsolutePath,
        Streaming = new() { BatchSize = settings.BatchSize, MaxBufferedBytes = settings.MaximumBufferBytes },
        SourceLimitation = request => SourceLimitation(request.Endpoint),
        Log = Console.Error.WriteLine
    };

    private static string? SourceLimitation(DataEndpoint endpoint)
    {
        if (endpoint.Location is InlineLocation or ConnectionLocation) return null;
        var format = new DataFormatResolver().Resolve(endpoint);
        return endpoint.Location is PathLocation && (format.Name is "csv" or "tsv" or "psv" or "xls" or "xlsx" or "parquet"
            || (string.IsNullOrEmpty(format.Name) && endpoint.Format?.Options.ContainsKey("delimiter") == true))
            ? null : "This source has no reader registered by the CLI. Embedded hosts can register additional reader providers.";
    }
}
