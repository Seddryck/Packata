using DubUrl;
using DubUrl.Querying.Dialects;
using DubUrl.Schema;
using Packata.Core.Contracts;
using Packata.Core.Provisioning;
using Packata.Core.Reading;
using Packata.Database;
using Packata.Provisioners.Arrow;
using Packata.Provisioners.Database;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class ProvisionCommand : AsyncCommand<ProvisionSettings>
{
    private static readonly ContractProvisioningOptions TargetOptions = new() { UseSourceQualifiers = false };
    private readonly CliConfiguration _configuration;
    private readonly Func<ConnectionUrl, IDataEndpointReaderFactory?, DubUrlProvisioner> _createProvisioner;

    public ProvisionCommand()
        : this(new(), CreateProvisionerFactory()) { }

    private static Func<ConnectionUrl, IDataEndpointReaderFactory?, DubUrlProvisioner> CreateProvisionerFactory()
    {
        var strategy = new ArrowTransferStrategy();
        return (connection, readers) => new(connection, readers, capabilities: null, transferStrategy: strategy);
    }

    internal ProvisionCommand(CliConfiguration configuration,
        Func<ConnectionUrl, IDataEndpointReaderFactory?, DubUrlProvisioner> createProvisioner)
    {
        _configuration = configuration;
        _createProvisioner = createProvisioner;
    }

    public override Task<int> ExecuteAsync(CommandContext context, ProvisionSettings settings, CancellationToken cancellationToken)
        => RunAsync(settings, cancellationToken);

    internal async Task<int> RunAsync(ProvisionSettings settings, CancellationToken cancellationToken)
    {
        var progress = new Progress();
        try
        {
            return await PlanAndExecuteAsync(settings, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            return ReportFailure(error, progress, cancellationToken);
        }
    }

    private async Task<int> PlanAndExecuteAsync(ProvisionSettings settings, Progress progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.OptionError() is { } optionError)
            return progress.Error(optionError, ExitCodes.Invocation);
        var dialect = PlanDialect(settings);
        progress.Stage = "contract source";
        using var source = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken,
            retainArchive: !settings.SchemaOnly && !settings.DryRun).ConfigureAwait(false);
        var contract = MapSource(source, cancellationToken);
        if (contract is null) return ExitCodes.InvalidDocument;

        progress.Stage = "schema planning";
        var plan = PlanSchema(contract, dialect, settings.Replace, progress, cancellationToken);
        if (plan is not null && !ReportPlan(plan)) return ExitCodes.InvalidDocument;
        var reviewResult = await ReviewAsync(settings, contract, plan, progress, cancellationToken).ConfigureAwait(false);
        if (reviewResult is { } exitCode) return exitCode;

        return await ExecutePlanAsync(settings, source, contract, dialect, plan, progress, cancellationToken).ConfigureAwait(false);
    }

    private static DataContract? MapSource(ContractSource source, CancellationToken cancellationToken)
    {
        var mapped = source.Map(cancellationToken);
        foreach (var diagnostic in mapped.Diagnostics) CommandOutput.Diagnostic(diagnostic);
        return mapped.IsSuccessful ? mapped.RequireValue() : null;
    }

    private static SchemaProvisioningPlan? PlanSchema(DataContract contract, IDialect? dialect, bool replace,
        Progress progress, CancellationToken cancellationToken)
    {
        if (dialect is null) return null;
        if (contract.Assets.FirstOrDefault(asset => asset.Schema is null) is { } missingSchema)
        {
            progress.AssetId = missingSchema.Id;
            throw new InvalidSchemaException("A declared schema is required for schema deployment.");
        }

        var creation = replace ? SchemaCreationOptions.DropIfExists : SchemaCreationOptions.None;
        var planner = new RelationalSchemaPlanner(dialect, new SchemaScriptRenderer(dialect, creation));
        return planner.PlanSchema(contract, TargetOptions, cancellationToken: cancellationToken);
    }

    private static async Task<int?> ReviewAsync(ProvisionSettings settings, DataContract contract,
        SchemaProvisioningPlan? plan, Progress progress, CancellationToken cancellationToken)
    {
        if (settings.DryRun || settings.Replace)
        {
            var sql = plan is null ? null : CommandOutput.Redact(plan.Script);
            if (!settings.DryRun && sql != plan?.Script)
            {
                return progress.Error("Replacement SQL contains credential-like text. Remove it from the contract before deployment.",
                    ExitCodes.InvalidDocument);
            }

            WriteReview(settings.DryRun ? Console.Out : Console.Error, sql, contract, !settings.SchemaOnly);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (settings.DryRun) return ExitCodes.Success;
        if (!settings.Replace || settings.Yes) return null;

        progress.Stage = "confirmation";
        return await ConfirmReplacementAsync(progress, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> ExecutePlanAsync(ProvisionSettings settings, ContractSource source, DataContract contract,
        IDialect? dialect, SchemaProvisioningPlan? plan, Progress progress, CancellationToken cancellationToken)
    {
        progress.Stage = "target configuration";
        cancellationToken.ThrowIfCancellationRequested();
        using var targetDatabase = new CliDatabase(_configuration, Directory.GetCurrentDirectory(), [],
            settings.Connectors, [], allowDownloads: false);
        var connection = await ResolveTargetAsync(settings, targetDatabase, cancellationToken).ConfigureAwait(false);
        if (dialect is not null && dialect.GetType().FullName != connection.Dialect.GetType().FullName)
            return progress.Error("The target connector does not match the reviewed SQL dialect.", ExitCodes.Invocation);

        progress.Stage = "source configuration";
        using var sourceDatabase = CreateSourceDatabase(settings, source, contract);
        var provisioner = _createProvisioner(connection, CreateReaders(source, sourceDatabase));

        progress.Stage = "target capabilities";
        if (UnsupportedOperation(provisioner.GetOperationSupport(), plan, settings.SchemaOnly) is { } unsupported)
            return progress.Error(unsupported, ExitCodes.Io);

        if (sourceDatabase is not null)
            await PreflightSourcesAsync(sourceDatabase, contract, progress, cancellationToken).ConfigureAwait(false);
        await ApplyPlanAsync(provisioner, plan, contract, settings.SchemaOnly, progress, cancellationToken).ConfigureAwait(false);
        return ExitCodes.Success;
    }

    private static ValueTask<ConnectionUrl> ResolveTargetAsync(ProvisionSettings settings, CliDatabase targetDatabase,
        CancellationToken cancellationToken)
    {
        var url = settings.Target ?? CliDatabase.ReadConnectionEnvironment(settings.TargetEnvironment!, "--target-env");
        var target = new DataEndpoint("provision-target", null, EndpointKind.Database, null,
            new ConnectionLocation("runtime", ConnectionUrl: url));
        return targetDatabase.ResolveAsync(target, cancellationToken);
    }

    private CliDatabase? CreateSourceDatabase(ProvisionSettings settings, ContractSource source, DataContract contract)
        => settings.SchemaOnly ? null : new CliDatabase(_configuration,
            source.BaseUri.IsFile ? source.BaseUri.LocalPath : string.Empty, contract.Endpoints,
            settings.Connectors, settings.ConnectionEnvironment,
            tokenOverrides: CliDatabase.ResolveTokenOverrides(contract.Endpoints, settings.AccessTokenFileEnvironment),
            allowDownloads: false);

    private static IDataEndpointReaderFactory? CreateReaders(ContractSource source, CliDatabase? database)
    {
        if (database is null) return null;
        var streams = source.Archive is { } archive
            ? new PreviewService.ArchiveStreamResolver(archive, source.ArchiveDescriptor!) : null;
        return PreviewService.CreateFactory(source.BaseUri, database.RuntimeConnectionsService, streams);
    }

    private static string? UnsupportedOperation(DatabaseOperationSupport support, SchemaProvisioningPlan? plan, bool schemaOnly)
    {
        if (plan is not null && !support.SchemaDeployment)
            return "The target connector does not support schema deployment.";
        if (!schemaOnly && !support.BulkLoading)
            return "The target connector does not support bulk loading.";
        return null;
    }

    private static async Task PreflightSourcesAsync(CliDatabase database, DataContract contract,
        Progress progress, CancellationToken cancellationToken)
    {
        progress.Stage = "source preflight";
        var checkedEndpoints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in contract.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var endpoint = SourceEndpoint(contract, asset);
            if (endpoint?.Location is not ConnectionLocation || !checkedEndpoints.Add(endpoint.Id)) continue;
            progress.AssetId = asset.Id;
            await database.ResolveAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        progress.AssetId = null;
    }

    private static async Task ApplyPlanAsync(DubUrlProvisioner provisioner, SchemaProvisioningPlan? plan,
        DataContract contract, bool schemaOnly, Progress progress, CancellationToken cancellationToken)
    {
        if (plan is not null)
        {
            progress.Stage = "schema deployment";
            cancellationToken.ThrowIfCancellationRequested();
            await provisioner.DeploySchemaAsync(plan, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!schemaOnly)
        {
            progress.Stage = "data loading";
            var diagnostics = await provisioner.LoadDataAsync(contract, TargetOptions, asset => progress.AssetId = asset.Id,
                cancellationToken).ConfigureAwait(false);
            foreach (var diagnostic in diagnostics) Report(diagnostic, MappingSeverity.Warning);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static int ReportFailure(Exception error, Progress progress, CancellationToken cancellationToken)
        => error switch
        {
            OperationCanceledException => progress.Error("Provisioning cancelled.", ExitCodes.Cancelled),
            CliException invalid => progress.Error(invalid.Message, ExitCodes.Invocation),
            DatabaseConnectionException connector when connector.Code.StartsWith("connector-", StringComparison.Ordinal)
                => progress.Error("A compatible installed connector is required. Check connector configuration and run packata connector list.", ExitCodes.Io),
            DatabaseTransferNotSupportedException unsupported => progress.Error(unsupported.Message, ExitCodes.Io),
            InvalidSchemaException invalid => progress.Error(invalid.Message, ExitCodes.InvalidDocument),
            _ when progress.Stage == "contract source" => ReportSourceFailure(error),
            _ when cancellationToken.IsCancellationRequested => progress.Error("Provisioning cancelled.", ExitCodes.Cancelled),
            _ => progress.Error("Provisioning failed. Check the contract, connection settings, and permissions.",
                progress.Stage == "schema planning" ? ExitCodes.InvalidDocument : ExitCodes.Io)
        };

    private static int ReportSourceFailure(Exception error)
    {
        CommandOutput.Diagnostic(CommandOutput.Failure(error));
        return CommandOutput.FailureExitCode(error);
    }

    private static IDialect? PlanDialect(ProvisionSettings settings)
    {
        string? scheme = null;
        if (settings.Target is { } target)
        {
            try { scheme = new Uri(DatabaseEndpointResolver.BuildConnectionUrl(new("runtime", ConnectionUrl: target))).Scheme; }
            catch (ArgumentException) { throw new CliException("--target must be a valid database connection URL."); }
        }
        if (settings.DataOnly) return null;

        var dialect = settings.Dialect ?? (scheme?.Split('+')[^1] switch
        {
            "pg" or "pgsql" or "postgres" => "postgresql",
            "mssql" => "sqlserver",
            "sq" => "sqlite",
            "duck" => "duckdb",
            var id => id
        });
        if (!OfflineSqlDialects.Catalog.Any(entry => entry.Id == dialect))
        {
            throw new CliException("Specify a supported SQL dialect with --dialect. Available IDs: "
                + string.Join(", ", OfflineSqlDialects.Catalog.Select(entry => entry.Id)) + ".");
        }
        return OfflineSqlDialects.Resolve(dialect!);
    }

    private static bool ReportPlan(SchemaProvisioningPlan plan)
    {
        var valid = true;
        foreach (var diagnostic in plan.Diagnostics)
        {
            var error = diagnostic.Code is "PROV002" or "PROV003" or "PROV008" or "PROV009";
            Report(diagnostic, error ? MappingSeverity.Error : MappingSeverity.Warning);
            valid &= !error;
        }
        return valid;
    }

    private static DataEndpoint? SourceEndpoint(DataContract contract, DataAsset asset)
        => asset.EndpointBindings.FirstOrDefault() is { } binding
            ? contract.Endpoints.FirstOrDefault(endpoint => endpoint.Id == binding.EndpointId)
            : null;

    private static void WriteReview(TextWriter output, string? sql, DataContract contract, bool loadData)
    {
        if (sql is not null) output.WriteLine(sql);
        if (!loadData) return;
        foreach (var asset in contract.Assets)
        {
            if (SourceEndpoint(contract, asset) is not null)
                output.WriteLine(CommandOutput.Redact($"Load data for asset '{asset.Id}'."));
            else
                Report(new("PROV001", asset.Id, "No resolvable endpoint binding is available; data loading will be skipped."), MappingSeverity.Warning);
        }
    }

    private static async Task<int?> ConfirmReplacementAsync(Progress progress, CancellationToken cancellationToken)
    {
        if (Console.IsInputRedirected || Console.IsErrorRedirected)
            return progress.Error("--replace requires --yes when confirmation is unavailable.", ExitCodes.Invocation);

        Console.Error.Write("Replacement drops existing target tables and their data. Confirm [y/N] ");
        while (!Console.KeyAvailable)
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var accepted = Console.ReadKey(intercept: true).Key == ConsoleKey.Y;
        Console.Error.WriteLine(accepted ? "yes" : "no");
        return accepted ? null : progress.Error("Replacement declined.", ExitCodes.Cancelled);
    }

    private static void Report(ProvisioningDiagnostic diagnostic, MappingSeverity severity)
        => CommandOutput.Diagnostic(new(diagnostic.Code, severity, diagnostic.AssetId, diagnostic.Message));

    private sealed class InvalidSchemaException(string message) : Exception(message);

    private sealed class Progress
    {
        public string Stage { get; set; } = "options";
        public string? AssetId { get; set; }

        public int Error(string message, int exitCode)
        {
            var location = AssetId is null ? Stage : $"{Stage}, asset '{AssetId}'";
            CommandOutput.Diagnostic(new("CLI160", MappingSeverity.Error, location, message));
            return exitCode;
        }
    }
}
