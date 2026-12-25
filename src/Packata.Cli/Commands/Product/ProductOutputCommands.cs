using Packata.Application;
using Packata.Application.Products;
using Packata.Core.Contracts;
using Packata.Http;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class ProductServeCommand : AsyncCommand<ProductServeSettings>
{
    public override Task<int> ExecuteAsync(CommandContext context, ProductServeSettings settings, CancellationToken cancellationToken)
        => ProductOutputCommands.RunAsync(settings, cancellationToken);
}

internal sealed class ProductPreviewCommand : AsyncCommand<ProductPreviewSettings>
{
    public override Task<int> ExecuteAsync(CommandContext context, ProductPreviewSettings settings, CancellationToken cancellationToken)
        => ProductOutputCommands.RunAsync(settings, cancellationToken);
}

internal static class ProductOutputCommands
{
    internal static async Task<int> RunAsync(ProductOutputSettings settings, CancellationToken cancellationToken)
    {
        ProductOutputAsset? previewAsset = null;
        IReadOnlyDictionary<string, string> locations;
        try { locations = ProductResolveCommand.ParseLocations(settings.Contracts); }
        catch (ArgumentException error)
        {
            CommandOutput.Diagnostic(new("CLI002", MappingSeverity.Error, "--contract", error.Message));
            return ExitCodes.Invocation;
        }

        try
        {
            var remote = settings is ProductPreviewSettings { Remote: true };
            var plan = await PlanAsync(settings, locations, remote, cancellationToken).ConfigureAwait(false);
            if (plan is null) return ExitCodes.InvalidDocument;

            using var database = remote ? null : OpenDatabase(plan, settings);
            var baseUri = plan.Assets is [var asset] ? asset.SourceBaseUri : plan.BaseUri;
            var readers = PreviewService.CreateFactory(baseUri, database?.RuntimeConnectionsService,
                stagingMaximumBytes: settings.StagingMaximumBytes);
            if (settings is ProductPreviewSettings preview)
            {
                previewAsset = plan.Assets.Single();
                return await PreviewAsync(previewAsset, readers, preview, cancellationToken).ConfigureAwait(false);
            }
            return await ServeAsync(plan, readers, database, (ProductServeSettings)settings, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return settings is ProductServeSettings ? ExitCodes.Success : ExitCodes.Cancelled;
        }
        catch (Exception error)
        {
            WriteDiagnostic(settings, Failure(error, settings, previewAsset));
            return settings is ProductServeSettings ? ExitCodes.Invocation : CommandOutput.FailureExitCode(error);
        }
    }

    private static async Task<ProductOutputPlan?> PlanAsync(ProductOutputSettings settings,
        IReadOnlyDictionary<string, string> locations, bool remote, CancellationToken cancellationToken)
    {
        var result = await ProductOutputService.PlanAsync(settings.Source, settings.PortId, locations, settings.Selections(),
            remote, new CliConfiguration().MappingOptions(), cancellationToken).ConfigureAwait(false);
        foreach (var diagnostic in result.Diagnostics) WriteDiagnostic(settings, diagnostic);
        if (!result.IsSuccessful) return null;

        var plan = result.RequireValue();
        if (settings is ProductPreviewSettings && plan.Assets.Count > 1)
        {
            throw new DataPreviewSelectionException(DataPreviewSelectionFailure.Binding,
                "This output port exposes multiple assets. Select one with --asset for preview.");
        }
        return plan;
    }

    private static void WriteDiagnostic(ProductOutputSettings settings, MappingDiagnostic diagnostic)
    {
        var mode = settings switch
        {
            ProductServeSettings => "Output publication",
            ProductPreviewSettings { Remote: true } => "Remote preview",
            _ => "Local preview"
        };
        CommandOutput.Diagnostic(diagnostic with { Message = $"{mode}: {diagnostic.Message}" });
    }

    private static MappingDiagnostic Failure(Exception error, ProductOutputSettings settings, ProductOutputAsset? asset)
        => error switch
        {
            DataPreviewSelectionException selection => PreviewService.SelectionFailure(selection).Diagnostic,
            ArgumentException { ParamName: nameof(AssetHttpOptions.DataPath) or nameof(ServedAsset.Route) } route
                => ServePublication.Invalid(route.Message).Diagnostic,
            ContractOperationException failure => failure.Diagnostic,
            _ when settings is ProductServeSettings => ServePublication.Invalid("Check the output route, listener, source binding and reader availability.").Diagnostic,
            _ => PreviewCommand.PreviewFailure(error, asset?.Request.Endpoint, asset?.Asset.Id ?? settings.PortId)
        };

    private static CliDatabase? OpenDatabase(ProductOutputPlan plan, ProductOutputSettings settings)
    {
        var endpoints = plan.Contract.Endpoints;
        CliDatabase.ResolveOverrides(endpoints, settings.ConnectionEnvironment);
        var tokens = CliDatabase.ResolveTokenOverrides(endpoints, settings.AccessTokenFileEnvironment);
        CliDatabase.ParsePairs(settings.Connectors, "--connector");
        return plan.Assets.Any(asset => asset.Request.Endpoint.Location is ConnectionLocation)
            ? new CliDatabase(new CliConfiguration(), plan.BaseUri.LocalPath, endpoints, settings.Connectors,
                settings.ConnectionEnvironment, tokenOverrides: tokens)
            : null;
    }

    private static async Task<int> PreviewAsync(ProductOutputAsset asset, PreviewReaderFactory readers,
        ProductPreviewSettings settings, CancellationToken cancellationToken)
    {
        var api = settings.Remote ? PreviewCommand.CreateApiPreview(settings.ApiTokenEnvironment) : null;
        var sample = await ProductOutputService.PreviewAsync(asset, readers,
            new(settings.Limit, settings.Columns?.Split(',', StringSplitOptions.TrimEntries)), api, cancellationToken).ConfigureAwait(false);
        using var output = new OutputDestination(settings.Output);
        PreviewPresenter.Write(PreviewService.ToSample(sample), settings.OutputFormat, output.Console, output.Writer);
        output.Commit();
        return ExitCodes.Success;
    }

    private static async Task<int> ServeAsync(ProductOutputPlan plan, PreviewReaderFactory readers,
        CliDatabase? database, ProductServeSettings settings, CancellationToken cancellationToken)
    {
        IEnumerable<string> formats = plan.Assets[0].Publication is null
            ? ["ndjson", "avro", "arrow"] : plan.Assets.Select(item => item.Publication!.Format).Distinct();
        var representations = formats.ToDictionary(format => format, ServeCommand.CreateRepresentation);
        var assets = new List<ServedAsset>();
        foreach (var item in plan.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = plan.Assets.Count > 1 && item.SourceBaseUri != plan.BaseUri
                ? ServeCommand.ResolvePaths(item.Request, item.SourceBaseUri) : item.Request;
            if (!readers.CanRead(request))
                throw ServePublication.Invalid($"No reader is available for output asset '{item.Asset.Id}'.");
            if (request.Endpoint.Location is ConnectionLocation)
                await database!.ResolveAsync(request.Endpoint, cancellationToken).ConfigureAwait(false);

            assets.Add(new ServedAsset(plan.Contract, item.Asset.Id, item.BindingIndex, (_, _, _) => request)
            {
                Route = item.Publication is { } route
                    ? new(route.Url.AbsolutePath, representations[route.Format].MediaType) : null
            });
        }

        var options = ServeCommand.CreateHostOptions(settings.Address, settings.ListenPort, settings.BatchSize,
            settings.MaximumBufferBytes, plan.Assets[0].Publication?.Url) with
        {
            RequireAvailableRepresentation = true,
            ProductPort = new(CommandOutput.Redact(plan.Product.Id),
                plan.Product.Version is { } version ? CommandOutput.Redact(version) : null,
                CommandOutput.Redact(plan.Port.Id!), CommandOutput.Redact(plan.Port.Name),
                plan.Port.Version is { } portVersion ? CommandOutput.Redact(portVersion) : null)
        };
        return await ServeCommand.ServeAsync(assets.ToArray(), readers, representations.Values.ToArray(), options, cancellationToken)
            .ConfigureAwait(false);
    }
}
