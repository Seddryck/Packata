using DubUrl;
using DubUrl.Querying.Dialects;
using DubUrl.Schema;
using Packata.Core.Contracts;
using Packata.Core.Provisioning;
using Packata.Core.Reading;
using Packata.Database;
using Packata.Provisioners.Database;
using Spectre.Console.Cli;

namespace Packata.Cli;

internal sealed class ProvisionCommand : AsyncCommand<ProvisionSettings>
{
    private static readonly ContractProvisioningOptions TargetOptions = new() { UseSourceQualifiers = false };
    private readonly CliConfiguration _configuration;
    private readonly Func<ConnectionUrl, IDataEndpointReaderFactory?, DubUrlProvisioner> _createProvisioner;

    public ProvisionCommand()
        : this(new(), (connection, readers) => new(connection, readers)) { }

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
        var stage = "options";
        string? assetId = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (settings.OptionError() is { } optionError)
                return Error(stage, optionError, ExitCodes.Invocation);
            var dialect = PlanDialect(settings);
            stage = "contract source";
            using var source = await ContractSource.LoadAsync(settings.Source, settings.InputFormat, cancellationToken,
                retainArchive: !settings.SchemaOnly && !settings.DryRun).ConfigureAwait(false);
            var mapped = source.Map(cancellationToken);
            foreach (var diagnostic in mapped.Diagnostics) CommandOutput.Diagnostic(diagnostic);
            if (!mapped.IsSuccessful) return ExitCodes.InvalidDocument;
            var contract = mapped.RequireValue();

            stage = "schema planning";
            SchemaProvisioningPlan? plan = null;
            if (dialect is not null)
            {
                if (contract.Assets.FirstOrDefault(asset => asset.Schema is null) is { } missingSchema)
                    return Error(stage, "A declared schema is required for schema deployment.", ExitCodes.InvalidDocument, missingSchema.Id);
                var renderer = new SchemaScriptRenderer(dialect,
                    settings.Replace ? SchemaCreationOptions.DropIfExists : SchemaCreationOptions.None);
                plan = new RelationalSchemaPlanner(dialect, renderer).PlanSchema(contract, TargetOptions, cancellationToken: cancellationToken);
                if (!ReportPlan(plan)) return ExitCodes.InvalidDocument;
            }

            if (settings.DryRun || settings.Replace)
            {
                var reviewSql = plan is null ? null : CommandOutput.Redact(plan.Script);
                if (!settings.DryRun && reviewSql != plan?.Script)
                {
                    return Error(stage, "Replacement SQL contains credential-like text. Remove it from the contract before deployment.",
                        ExitCodes.InvalidDocument);
                }
                WriteReview(settings.DryRun ? Console.Out : Console.Error, reviewSql, contract, !settings.SchemaOnly);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (settings.DryRun) return ExitCodes.Success;
            if (settings.Replace && !settings.Yes)
            {
                stage = "confirmation";
                if (Console.IsInputRedirected || Console.IsErrorRedirected)
                    return Error(stage, "--replace requires --yes when confirmation is unavailable.", ExitCodes.Invocation);
                if (!await ConfirmReplacementAsync(cancellationToken).ConfigureAwait(false))
                    return Error(stage, "Replacement declined.", ExitCodes.Cancelled);
            }

            stage = "target configuration";
            cancellationToken.ThrowIfCancellationRequested();
            var targetUrl = settings.Target ?? CliDatabase.ReadConnectionEnvironment(settings.TargetEnvironment!, "--target-env");
            var target = new DataEndpoint("provision-target", null, EndpointKind.Database, null,
                new ConnectionLocation("runtime", ConnectionUrl: targetUrl));
            using var targetDatabase = new CliDatabase(_configuration, Directory.GetCurrentDirectory(), [],
                settings.Connectors, [], allowDownloads: false);
            var connection = await targetDatabase.ResolveAsync(target, cancellationToken).ConfigureAwait(false);
            if (dialect is not null && dialect.GetType().FullName != connection.Dialect.GetType().FullName)
                return Error(stage, "The target connector does not match the reviewed SQL dialect.", ExitCodes.Invocation);

            stage = "source configuration";
            using var sourceDatabase = settings.SchemaOnly ? null : new CliDatabase(_configuration,
                source.BaseUri.IsFile ? source.BaseUri.LocalPath : string.Empty, contract.Endpoints,
                settings.Connectors, settings.ConnectionEnvironment,
                tokenOverrides: CliDatabase.ResolveTokenOverrides(contract.Endpoints, settings.AccessTokenFileEnvironment),
                allowDownloads: false);
            var streams = source.Archive is { } archive
                ? new PreviewService.ArchiveStreamResolver(archive, source.ArchiveDescriptor!) : null;
            var readers = sourceDatabase is null ? null
                : PreviewService.CreateFactory(source.BaseUri, sourceDatabase.RuntimeConnectionsService, streams);
            var provisioner = _createProvisioner(connection, readers);

            stage = "target capabilities";
            var support = provisioner.GetOperationSupport();
            if (plan is not null && !support.SchemaDeployment)
                return Error(stage, "The target connector does not support schema deployment.", ExitCodes.Io);
            if (!settings.SchemaOnly && !support.BulkLoading)
                return Error(stage, "The target connector does not support bulk loading.", ExitCodes.Io);

            if (sourceDatabase is not null)
            {
                stage = "source preflight";
                var checkedEndpoints = new HashSet<string>(StringComparer.Ordinal);
                foreach (var asset in contract.Assets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var endpoint = SourceEndpoint(contract, asset);
                    if (endpoint?.Location is not ConnectionLocation || !checkedEndpoints.Add(endpoint.Id)) continue;
                    assetId = asset.Id;
                    await sourceDatabase.ResolveAsync(endpoint, cancellationToken).ConfigureAwait(false);
                }
                assetId = null;
            }

            if (plan is not null)
            {
                stage = "schema deployment";
                cancellationToken.ThrowIfCancellationRequested();
                provisioner.DeploySchema(plan);
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (!settings.SchemaOnly)
            {
                stage = "data loading";
                var diagnostics = await provisioner.LoadDataAsync(contract, TargetOptions, asset => assetId = asset.Id,
                    cancellationToken).ConfigureAwait(false);
                foreach (var diagnostic in diagnostics) Report(diagnostic, MappingSeverity.Warning);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return ExitCodes.Success;
        }
        catch (OperationCanceledException)
        {
            return Error(stage, "Provisioning cancelled.", ExitCodes.Cancelled, assetId);
        }
        catch (CliException error)
        {
            return Error(stage, error.Message, ExitCodes.Invocation, assetId);
        }
        catch (DatabaseConnectionException error) when (error.Code.StartsWith("connector-", StringComparison.Ordinal))
        {
            return Error(stage, "A compatible installed connector is required. Check connector configuration and run packata connector list.", ExitCodes.Io, assetId);
        }
        catch (Exception error) when (stage == "contract source")
        {
            CommandOutput.Diagnostic(CommandOutput.Failure(error));
            return CommandOutput.FailureExitCode(error);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            return Error(stage, "Provisioning cancelled.", ExitCodes.Cancelled, assetId);
        }
        catch (Exception)
        {
            return Error(stage, "Provisioning failed. Check the contract, connection settings, and permissions.",
                stage == "schema planning" ? ExitCodes.InvalidDocument : ExitCodes.Io, assetId);
        }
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

    private static async Task<bool> ConfirmReplacementAsync(CancellationToken cancellationToken)
    {
        Console.Error.Write("Replacement drops existing target tables and their data. Confirm [y/N] ");
        while (!Console.KeyAvailable)
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var accepted = Console.ReadKey(intercept: true).Key == ConsoleKey.Y;
        Console.Error.WriteLine(accepted ? "yes" : "no");
        return accepted;
    }

    private static void Report(ProvisioningDiagnostic diagnostic, MappingSeverity severity)
        => CommandOutput.Diagnostic(new(diagnostic.Code, severity, diagnostic.AssetId, diagnostic.Message));

    private static int Error(string stage, string message, int exitCode, string? assetId = null)
    {
        var location = assetId is null ? stage : $"{stage}, asset '{assetId}'";
        CommandOutput.Diagnostic(new("CLI160", MappingSeverity.Error, location, message));
        return exitCode;
    }
}
