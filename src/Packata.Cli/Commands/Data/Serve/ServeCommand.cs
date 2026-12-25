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
        catch (DataPreviewSelectionException exception)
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
        var (assets, baseUri) = await SelectAssetsAsync(source, contract, settings, cancellationToken).ConfigureAwait(false);
        using var database = OpenDatabase(contract, assets, baseUri, settings);
        var readers = database?.CreateReaders(baseUri) ?? CreateFileReaders(source, baseUri, settings);
        var representations = (publication?.Format ?? settings.Formats).Split(',', StringSplitOptions.TrimEntries)
            .Select(CreateRepresentation).ToArray();
        var options = CreateHostOptions(settings.Address, settings.Port, settings.BatchSize, settings.MaximumBufferBytes,
            publication?.Url) with { DataPath = publication?.Url.AbsolutePath, SourceLimitation = request => SourceLimitation(request.Endpoint) };
        return await ServeAsync(assets, readers, representations, options, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> ServeAsync(ServedAsset[] assets, IDataEndpointReaderFactory readers,
        IAssetRepresentation[] representations, AssetHttpOptions options, CancellationToken cancellationToken)
    {
        await using var host = await AssetHttpHost.StartAsync(assets, readers, representations, options, cancellationToken).ConfigureAwait(false);
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(host.Readiness, new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            .ConfigureAwait(false);
        await Console.Out.FlushAsync(cancellationToken).ConfigureAwait(false);
        await host.WaitForShutdownAsync(cancellationToken).ConfigureAwait(false);
        return ExitCodes.Success;
    }

    private static async Task<(ServedAsset[] Assets, Uri BaseUri)> SelectAssetsAsync(ContractSource source,
        DataContract contract, ServeSettings settings, CancellationToken cancellationToken)
    {
        var document = source.Archive is null ? source.ParsedDocument : source.ParsedDocument with { BaseUri = null };
        var assets = new List<ServedAsset>();
        var baseUri = source.BaseUri;
        foreach (var id in settings.Assets)
        {
            var asset = ContractSelection.Asset(contract, id);
            var external = await DataPreviewService.SelectExternalRequestAsync(document, asset,
                settings.Binding, cancellationToken).ConfigureAwait(false);
            if (external is { } selection && settings.Assets.Length == 1) baseUri = selection.BaseUri;
            var request = external?.Request ?? DataPreviewService.SelectRequest(contract, asset, settings.Binding);
            if (external is { } multiple && settings.Assets.Length > 1) request = ResolvePaths(request, multiple.BaseUri);
            assets.Add(new ServedAsset(contract, id, settings.Binding ?? 0, (_, _, _) => request));
        }
        return (assets.ToArray(), baseUri);
    }

    internal static DataEndpointReadRequest ResolvePaths(DataEndpointReadRequest request, Uri baseUri)
    {
        if (request.Endpoint.Location is not PathLocation paths) return request;
        var absolute = paths.Paths.Select(path => Uri.TryCreate(path, UriKind.Absolute, out _) ? path :
            Path.GetFullPath(path, baseUri.LocalPath)).ToArray();
        return request with { Endpoint = request.Endpoint with { Location = paths with { Paths = absolute } } };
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

    internal static IAssetRepresentation CreateRepresentation(string format)
        => format switch
        {
            "ndjson" => new NdjsonRepresentation(),
            "avro" => new AvroRepresentation(),
            "arrow" => new ArrowRepresentation(),
            _ => throw new ArgumentException("Unsupported representation.")
        };

    internal static AssetHttpOptions CreateHostOptions(string? address, int? port, int batchSize, int maximumBufferBytes,
        Uri? url) => new()
    {
        Address = address is not null ? IPAddress.Parse(address) :
            url is { IsLoopback: true } && IPAddress.TryParse(url.Host, out var ip) ? ip : IPAddress.Loopback,
        Port = port ?? (url is { IsLoopback: true } ? url.Port : 0),
        Streaming = new() { BatchSize = batchSize, MaxBufferedBytes = maximumBufferBytes },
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
