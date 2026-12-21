using DubUrl;
using DubUrl.BulkCopy;
using DubUrl.Querying.Dialects;
using DubUrl.Schema;
using DubUrl.Schema.Builders;
using DubUrl.Schema.Constraints;
using Packata.Core;
using Packata.Core.Contracts;
using Packata.Core.Provisioning;
using Packata.Core.Reading;
using Packata.Database;

namespace Packata.Provisioners.Database;

public class DubUrlProvisioner : IDataContractProvisioner
{
    protected SchemaScriptRenderer ScriptRenderer { get; }
    protected SchemaScriptDeployer ScriptDeployer { get; }
    protected DbTypeMapper DbTypeMapper { get; }
    protected BulkCopyEngineFactory BulkCopyEngineFactory { get; }
    protected IDataEndpointReaderFactory? ReaderFactory { get; }
    protected IDatabaseOperationCapabilities Capabilities { get; }
    private readonly IDatabaseTransferStrategy? _transferStrategy;
    protected IDialect Dialect { get; }
    public ConnectionUrl ConnectionUrl { get; }

    protected internal DubUrlProvisioner(ConnectionUrl connectionUrl,
        SchemaScriptRenderer? scriptRenderer = null, SchemaScriptDeployer? deployer = null,
        DbTypeMapper? dbTypeMapper = null, BulkCopyEngineFactory? bulkCopyEngineFactory = null,
        IDataEndpointReaderFactory? readerFactory = null, IDatabaseOperationCapabilities? capabilities = null)
        : this(connectionUrl, scriptRenderer, deployer, dbTypeMapper, bulkCopyEngineFactory, readerFactory, capabilities, null) { }

    protected internal DubUrlProvisioner(ConnectionUrl connectionUrl,
        SchemaScriptRenderer? scriptRenderer, SchemaScriptDeployer? deployer, DbTypeMapper? dbTypeMapper,
        BulkCopyEngineFactory? bulkCopyEngineFactory, IDataEndpointReaderFactory? readerFactory,
        IDatabaseOperationCapabilities? capabilities, IDatabaseTransferStrategy? transferStrategy)
    {
        ConnectionUrl = connectionUrl;
        Dialect = GetDialect(connectionUrl);
        ScriptRenderer = scriptRenderer ?? new(Dialect, SchemaCreationOptions.None);
        ScriptDeployer = deployer ?? new();
        DbTypeMapper = dbTypeMapper ?? new();
        BulkCopyEngineFactory = bulkCopyEngineFactory ?? new();
        ReaderFactory = readerFactory;
        _transferStrategy = transferStrategy;
        Capabilities = capabilities ?? new DubUrlOperationCapabilities(transferStrategy);
    }

    public DubUrlProvisioner(ConnectionUrl connectionUrl)
        : this(connectionUrl, new SchemaScriptRenderer(GetDialect(connectionUrl)), new SchemaScriptDeployer(), new DbTypeMapper()) { }

    public DubUrlProvisioner(ConnectionUrl connectionUrl, IDataEndpointReaderFactory? readerFactory,
        IDatabaseOperationCapabilities? capabilities = null)
        : this(connectionUrl, null, null, null, null, readerFactory, capabilities) { }

    public DubUrlProvisioner(ConnectionUrl connectionUrl, IDataEndpointReaderFactory? readerFactory,
        IDatabaseOperationCapabilities? capabilities, IDatabaseTransferStrategy transferStrategy)
        : this(connectionUrl, null, null, null, null, readerFactory, capabilities, transferStrategy) { }

    public DatabaseOperationSupport GetOperationSupport()
    {
        try { return Capabilities.GetSupport(ConnectionUrl); }
        catch (DatabaseConnectionException) { throw; }
        catch
        {
            throw new DatabaseConnectionException("database-preflight-failed",
                "Database operation support could not be resolved. Check the configured provider and its runtime prerequisites.");
        }
    }

    private void RequireOperation(DatabaseOperation operation)
    {
        if (!GetOperationSupport().Supports(operation))
            throw new DatabaseOperationNotSupportedException(operation, ConnectionUrl.Dialect.GetType().Name);
    }

    private static IDialect GetDialect(ConnectionUrl connectionUrl)
    {
        try { return connectionUrl.Dialect; }
        catch
        {
            var builder = new DialectRegistryBuilder(); builder.AddDialect<AnsiDialect>(["ansi"]);
            return builder.Build().Get<AnsiDialect>();
        }
    }

    public IReadOnlyList<ProvisioningDiagnostic> DeploySchema(DataContract contract,
        ContractProvisioningOptions? options = null)
    {
        var plan = PlanSchema(contract, options);
        DeploySchema(plan);
        return plan.Diagnostics;
    }

    public void DeploySchema(SchemaProvisioningPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (BlocksDeployment(plan)) return;
        if (plan.Commands is { } commands)
        {
            var providerCommands = commands.Select(command => new SchemaSqlCommand(command.CommandText,
                Enum.Parse<SchemaSqlOperation>(command.Operation), command.ObjectName, command.IsProceduralBlock)).ToArray();
            ScriptDeployer.DeploySchema(ConnectionUrl, providerCommands);
            return;
        }

        ScriptDeployer.DeploySchema(ConnectionUrl, plan.Script);
    }

    public SchemaProvisioningPlan PlanSchema(DataContract contract, ContractProvisioningOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        RequireOperation(DatabaseOperation.SchemaDeployment);
        return new RelationalSchemaPlanner(Dialect, ScriptRenderer, DbTypeMapper).PlanSchema(contract, options);
    }

    public Task<IReadOnlyList<ProvisioningDiagnostic>> LoadDataAsync(DataContract contract,
        CancellationToken cancellationToken = default)
        => LoadDataAsync(contract, new(), null, cancellationToken);

    public async Task<IReadOnlyList<ProvisioningDiagnostic>> LoadDataAsync(DataContract contract,
        ContractProvisioningOptions options, Action<DataAsset>? loadingAsset, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contract);
        cancellationToken.ThrowIfCancellationRequested();
        RequireOperation(DatabaseOperation.BulkLoading);
        var readerFactory = ReaderFactory ?? throw new InvalidOperationException(
            "A canonical endpoint reader factory is required to load data.");
        var diagnostics = new List<ProvisioningDiagnostic>();
        var resolver = new RelationalObjectNameResolver(Dialect, contract, options.UseSourceQualifiers);
        IBulkCopyEngine? bulkCopy = _transferStrategy is null ? BulkCopyEngineFactory.Create(ConnectionUrl) : null;
        try
        {
            foreach (var asset in contract.Assets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var binding = asset.EndpointBindings.FirstOrDefault();
                var endpoint = binding is null ? null : contract.Endpoints.FirstOrDefault(x => x.Id == binding.EndpointId);
                if (endpoint is null)
                {
                    diagnostics.Add(new("PROV001", asset.Id,
                        "No resolvable endpoint binding is available; data loading was skipped."));
                    continue;
                }
                loadingAsset?.Invoke(asset);
                var request = new DataEndpointReadRequest(endpoint, asset.Schema, binding!.AssetPath);
                var identity = resolver.Resolve(asset, diagnostics);
                var transfer = _transferStrategy is null ? null : await _transferStrategy.PrepareAsync(
                    readerFactory, request, ConnectionUrl, identity, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (transfer?.WriteAsync is { } write)
                {
                    await write(cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }
                if (transfer?.SupportsRows == false || !Capabilities.SupportsRowBulkCopy(ConnectionUrl))
                    throw new DatabaseTransferNotSupportedException(asset.Id);
                bulkCopy ??= BulkCopyEngineFactory.Create(ConnectionUrl);
                using var reader = await readerFactory.OpenAsync(request, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                bulkCopy.Write(Dialect.SchemaSqlRenderer.RenderObjectName(
                    Dialect, identity.Catalog, identity.Database, identity.Schema, identity.Name), reader);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally { bulkCopy?.Dispose(); }
        return diagnostics;
    }

    public async Task<IReadOnlyList<ProvisioningDiagnostic>> ExecuteAsync(DataContract contract,
        ContractProvisioningOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contract);
        cancellationToken.ThrowIfCancellationRequested();
        RequireOperation(DatabaseOperation.BulkLoading);
        RequireOperation(DatabaseOperation.SchemaDeployment);
        if (ReaderFactory is null)
            throw new InvalidOperationException("A canonical endpoint reader factory is required to load data.");
        var plan = PlanSchema(contract, options);
        if (BlocksDeployment(plan)) return plan.Diagnostics;
        DeploySchema(plan);
        var diagnostics = new List<ProvisioningDiagnostic>(plan.Diagnostics);
        diagnostics.AddRange(await LoadDataAsync(contract, options ?? new(), null, cancellationToken).ConfigureAwait(false));
        return diagnostics;
    }

    private static bool BlocksDeployment(SchemaProvisioningPlan plan)
        => plan.Script.Length == 0 && plan.Diagnostics.Any(item => item.Code is "PROV002" or "PROV003" or "PROV008" or "PROV009");

    protected internal ITableBuilder Map(DataAsset asset, DatabaseObjectName tableName, DataContract contract,
        IReadOnlyDictionary<DataAsset, DatabaseObjectName> identities, ContractProvisioningOptions options,
        ICollection<ProvisioningDiagnostic> diagnostics)
        => new RelationalSchemaPlanner(Dialect, ScriptRenderer, DbTypeMapper).Map(asset, tableName, contract, identities, options, diagnostics);
}
