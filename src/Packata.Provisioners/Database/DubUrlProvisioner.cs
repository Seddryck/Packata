using DubUrl;
using DubUrl.Authentication;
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
    {
        ConnectionUrl = connectionUrl;
        Dialect = GetDialect(connectionUrl);
        ScriptRenderer = scriptRenderer ?? new(Dialect, SchemaCreationOptions.None);
        ScriptDeployer = deployer ?? new();
        DbTypeMapper = dbTypeMapper ?? new();
        BulkCopyEngineFactory = bulkCopyEngineFactory ?? new();
        ReaderFactory = readerFactory;
        Capabilities = capabilities ?? new DubUrlOperationCapabilities();
    }

    public DubUrlProvisioner(ConnectionUrl connectionUrl)
        : this(connectionUrl, new SchemaScriptRenderer(GetDialect(connectionUrl)), new SchemaScriptDeployer(), new DbTypeMapper()) { }

    public DubUrlProvisioner(ConnectionUrl connectionUrl, IDataEndpointReaderFactory? readerFactory,
        IDatabaseOperationCapabilities? capabilities = null)
        : this(connectionUrl, null, null, null, null, readerFactory, capabilities) { }

    public DubUrlProvisioner(ConnectionUrl connectionUrl, IDataEndpointReaderFactory? readerFactory,
        IDatabaseOperationCapabilities? capabilities, IDatabaseTransferStrategy transferStrategy)
        : this(connectionUrl, readerFactory, capabilities ?? new DubUrlOperationCapabilities(transferStrategy))
        => _transferStrategy = transferStrategy;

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
        if (RuntimeDatabaseAuthentication.For(ConnectionUrl) is { } authenticated)
        {
            authenticated.Execute(connection => DeploySchema(connection, plan));
        }
        else
        {
            DeploySchema(ConnectionUrl, plan);
        }
    }

    public async Task DeploySchemaAsync(SchemaProvisioningPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();
        if (BlocksDeployment(plan)) return;
        if (RuntimeDatabaseAuthentication.For(ConnectionUrl) is { } authenticated)
        {
            if (plan.Commands is not { Count: 0 })
                await authenticated.UseOpenedConnectionAsync(connection => DeploySchema(connection, plan), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            DeploySchema(ConnectionUrl, plan);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private void DeploySchema(ConnectionUrl connection, SchemaProvisioningPlan plan)
    {
        if (plan.Commands is { } commands)
        {
            var providerCommands = commands.Select(command => new SchemaSqlCommand(command.CommandText,
                Enum.Parse<SchemaSqlOperation>(command.Operation), command.ObjectName, command.IsProceduralBlock)).ToArray();
            ScriptDeployer.DeploySchema(connection, providerCommands);
            return;
        }

        ScriptDeployer.DeploySchema(connection, plan.Script);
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
        var resolver = new RelationalObjectNameResolver(Dialect, contract, options.UseSourceQualifiers);
        var authenticated = RuntimeDatabaseAuthentication.For(ConnectionUrl);
        var bulkCopy = authenticated is null ? new Lazy<IBulkCopyEngine>(() => BulkCopyEngineFactory.Create(ConnectionUrl)) : null;
        try
        {
            if (_transferStrategy is null && bulkCopy is not null) _ = bulkCopy.Value;
            return await LoadAssetsAsync(contract, readerFactory, resolver, loadingAsset, bulkCopy, authenticated, cancellationToken).ConfigureAwait(false);
        }
        catch (ConnectionAuthenticationException error) when (authenticated is not null)
        { throw authenticated.Failure(error); }
        finally
        {
            if (bulkCopy?.IsValueCreated == true) bulkCopy.Value.Dispose();
        }
    }

    private async Task<IReadOnlyList<ProvisioningDiagnostic>> LoadAssetsAsync(DataContract contract,
        IDataEndpointReaderFactory readerFactory, RelationalObjectNameResolver resolver, Action<DataAsset>? loadingAsset,
        Lazy<IBulkCopyEngine>? bulkCopy, RuntimeDatabaseAuthentication? authenticated, CancellationToken cancellationToken)
    {
        var diagnostics = new List<ProvisioningDiagnostic>();
        foreach (var asset in contract.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = GetReadRequest(contract, asset);
            if (request is null)
            {
                diagnostics.Add(new("PROV001", asset.Id,
                    "No resolvable endpoint binding is available; data loading was skipped."));
                continue;
            }
            loadingAsset?.Invoke(asset);
            var identity = resolver.Resolve(asset, diagnostics);
            if (await TryWriteAlternativeAsync(readerFactory, request, identity, asset.Id, cancellationToken).ConfigureAwait(false))
                continue;
            await WriteRowsAsync(readerFactory, request, identity, bulkCopy?.Value, authenticated, cancellationToken).ConfigureAwait(false);
        }
        return diagnostics;
    }

    private static DataEndpointReadRequest? GetReadRequest(DataContract contract, DataAsset asset)
    {
        var binding = asset.EndpointBindings.FirstOrDefault();
        if (binding is null) return null;
        var endpoint = contract.Endpoints.FirstOrDefault(x => x.Id == binding.EndpointId);
        return endpoint is null ? null : new DataEndpointReadRequest(endpoint, asset.Schema, binding.AssetPath);
    }

    private async Task WriteRowsAsync(IDataEndpointReaderFactory readerFactory, DataEndpointReadRequest request,
        DatabaseObjectName identity, IBulkCopyEngine? bulkCopy, RuntimeDatabaseAuthentication? authenticated,
        CancellationToken cancellationToken)
    {
        using var reader = await readerFactory.OpenAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var name = Dialect.SchemaSqlRenderer.RenderObjectName(
            Dialect, identity.Catalog, identity.Database, identity.Schema, identity.Name);
        if (authenticated is not null)
        {
            await authenticated.UseOpenedConnectionAsync(connection =>
            {
                using var engine = BulkCopyEngineFactory.Create(connection);
                engine.Write(name, reader);
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            bulkCopy!.Write(name, reader);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<bool> TryWriteAlternativeAsync(IDataEndpointReaderFactory readerFactory, DataEndpointReadRequest request,
        DatabaseObjectName target, string assetId, CancellationToken cancellationToken)
    {
        var transfer = _transferStrategy is null ? null : await _transferStrategy.PrepareAsync(
            readerFactory, request, ConnectionUrl, target, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (transfer?.WriteAsync is { } write)
        {
            await write(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }
        if (transfer?.SupportsRows == false || !Capabilities.SupportsRowBulkCopy(ConnectionUrl))
            throw new DatabaseTransferNotSupportedException(assetId);
        return false;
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
        await DeploySchemaAsync(plan, cancellationToken).ConfigureAwait(false);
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
