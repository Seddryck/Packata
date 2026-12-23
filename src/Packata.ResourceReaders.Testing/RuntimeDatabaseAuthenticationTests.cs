using System.Data;
using System.Data.Common;
using System.Text.Json;
using DubUrl;
using DubUrl.Authentication;
using DubUrl.BulkCopy;
using DubUrl.Discovery;
using DubUrl.Mapping;
using DubUrl.Provider.SqlServer.Mapping;
using DubUrl.Provider.SqlServer.Sql;
using DubUrl.Provider.Sqlite.Mapping;
using DubUrl.Provider.Sqlite.Sql;
using DubUrl.Querying.Dialects;
using DubUrl.Querying.Parametrizing;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Moq;
using Moq.Protected;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Database;
using Packata.Provisioners.Database;
using Packata.ResourceReaders.Database;

namespace Packata.ResourceReaders.Testing;

public class RuntimeDatabaseAuthenticationTests
{
    private const string Secret = "sentinel/#%:&+";
    private const string Location = "mssql://server/database";

    [Test]
    public async Task Host_selects_credentials_by_identity_and_environment_and_observes_rotation()
    {
        using var source = new AsyncSource("alice", Secret);
        using var service = Service(endpoint => endpoint.Id == "orders" && endpoint.Environment == "production"
            ? DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)) : null);
        var endpoint = Endpoint(Location);
        var url = await service.ResolveAsync(endpoint);
        var ordinary = await service.ResolveAsync(endpoint with { Environment = "test" });
        var provisioner = new DubUrlProvisioner(url);
        _ = provisioner.GetOperationSupport();
        _ = url.Dialect;
        Assert.That(source.Calls, Is.Zero);
        Assert.That(url.Url, Is.EqualTo(Location));
        Assert.That(url.ToString(), Does.Not.Contain(Secret));

        await using var first = await url.ConnectAsync();
        Assert.That(new SqlConnectionStringBuilder(first.ConnectionString).Password, Is.EqualTo(Secret));
        source.Password = "rotated";
        await using var second = await url.ConnectAsync();
        Assert.That(new SqlConnectionStringBuilder(second.ConnectionString).Password, Is.EqualTo("rotated"));
        Assert.That(source.Calls, Is.EqualTo(2));
        Assert.That(first, Is.Not.SameAs(second));
        Assert.That(url.Parse(), Does.Not.Contain(Secret).And.Not.Contain("rotated"));
        using var legacy = ordinary.Connect();
        Assert.That(new SqlConnectionStringBuilder(legacy.ConnectionString).IntegratedSecurity, Is.True);
        Assert.That(() => url.Connect(), Throws.TypeOf<ConnectionAuthenticationException>()
            .With.Property("Code").EqualTo(AuthenticationDiagnosticCodes.SynchronousCredentialsRequired));
        service.Dispose();
        Assert.That(source.Disposed, Is.False);
    }

    [TestCase(null, "alice")]
    [TestCase("alice", "alice")]
    public async Task External_password_supplements_url_username(string? username, string expected)
    {
        using var source = new AsyncSource(username, Secret);
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)));
        var url = await service.ResolveAsync(Endpoint("mssql://alice@server/database"));
        await using var connection = await url.ConnectAsync();
        var credentials = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Multiple(() =>
        {
            Assert.That(credentials.UserID, Is.EqualTo(expected));
            Assert.That(credentials.Password, Is.EqualTo(Secret));
            Assert.That(credentials.IntegratedSecurity, Is.False);
            Assert.That(url.Url, Does.Not.Contain(Secret).And.Not.Contain(Uri.EscapeDataString(Secret)));
        });
    }

    [Test]
    public async Task Fixed_password_only_runtime_options_remain_a_convenience_path()
    {
        using var service = Service(_ => null);
        var url = service.Resolve(new ConnectionLocation("mssql", ConnectionUrl: "mssql://alice@server/database"),
            new DatabaseRuntimeOptions(Password: Secret));
        await using var connection = await url.ConnectAsync();
        var credentials = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.That(credentials.UserID, Is.EqualTo("alice"));
        Assert.That(credentials.Password, Is.EqualTo(Secret));
        Assert.That(url.Url, Does.Not.Contain(Secret));
    }

    [TestCase("mssql://alice:sentinel@server/database")]
    [TestCase("mssql://alice:@server/database")]
    [TestCase("mssql://server/database?UID=sentinel")]
    [TestCase("mssql://server/database?Password=")]
    [TestCase("mssql://server/database?Trusted_Connection=true")]
    public async Task Competing_credentials_are_rejected_without_invoking_source(string location)
    {
        using var source = new AsyncSource("alice", Secret);
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)));
        var error = await Assert.ThrowsAsync<DatabaseConnectionException>(async () => await service.ResolveAsync(Endpoint(location)));
        Assert.Multiple(() =>
        {
            Assert.That(error!.Code, Is.EqualTo(AuthenticationDiagnosticCodes.CredentialConflict));
            Assert.That(error.EndpointId, Is.EqualTo("orders"));
            Assert.That(error.ToString(), Does.Not.Contain("sentinel"));
            Assert.That(source.Calls, Is.Zero);
        });
    }

    [Test]
    public async Task Mismatched_source_username_is_rejected_at_connection_creation()
    {
        using var source = new AsyncSource("bob", Secret);
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)));
        var error = await Assert.ThrowsAsync<DatabaseConnectionException>(async () => await service.OpenAsync(Endpoint("mssql://alice@server/database")));
        Assert.That(error!.Code, Is.EqualTo(AuthenticationDiagnosticCodes.CredentialConflict));
        Assert.That(error.EndpointId, Is.EqualTo("orders"));
        Assert.That(source.Calls, Is.EqualTo(1));
    }

    [TestCase(null, AuthenticationDiagnosticCodes.MissingCredentials)]
    [TestCase("", null)]
    public async Task Absent_and_explicitly_empty_passwords_are_distinct(string? password, string? code)
    {
        using var source = new AsyncSource("alice", password);
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)));
        var url = await service.ResolveAsync(Endpoint(Location));
        if (code is not null)
        {
            Assert.That(async () => await url.ConnectAsync(), Throws.TypeOf<ConnectionAuthenticationException>().With.Property("Code").EqualTo(code));
        }
        else
        {
            await using var connection = await url.ConnectAsync();
            Assert.That(new SqlConnectionStringBuilder(connection.ConnectionString).Password, Is.Empty);
        }
    }

    [Test]
    public async Task Empty_sql_server_account_does_not_fall_back_to_integrated_authentication()
    {
        using var service = Service(_ => new DatabaseRuntimeOptions("", ""));
        var url = await service.ResolveAsync(Endpoint(Location));
        var error = await Assert.ThrowsAsync<ConnectionAuthenticationException>(async () => { await using var opened = await url.ConnectAsync(); });
        Assert.That(error!.Code, Is.EqualTo(AuthenticationDiagnosticCodes.UnsupportedAuthentication));
    }

    [Test]
    public async Task Concurrent_endpoint_resolutions_do_not_share_credentials_or_connections()
    {
        using var first = new AsyncSource("alice", "first");
        using var second = new AsyncSource("bob", "second");
        using var service = Service(endpoint => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(
            endpoint.Id == "orders" ? first : second)));
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(async index =>
        {
            var endpoint = Endpoint(Location) with { Id = index % 2 == 0 ? "orders" : "customers" };
            var url = await service.ResolveAsync(endpoint);
            return await url.ConnectAsync();
        }));
        try
        {
            Assert.That(results.Distinct().Count(), Is.EqualTo(20));
            for (var index = 0; index < results.Length; index++)
            {
                var parsed = new SqlConnectionStringBuilder(results[index].ConnectionString);
                Assert.That(parsed.UserID, Is.EqualTo(index % 2 == 0 ? "alice" : "bob"));
                Assert.That(parsed.Password, Is.EqualTo(index % 2 == 0 ? "first" : "second"));
            }
            Assert.That(first.Calls, Is.EqualTo(10));
            Assert.That(second.Calls, Is.EqualTo(10));
        }
        finally
        {
            foreach (var connection in results) await connection.DisposeAsync();
        }
    }

    [Test]
    public async Task Native_file_database_rejects_an_account_credential_source_without_resolving_it()
    {
        using var source = new AsyncSource("alice", Secret);
        var dialects = new DialectRegistryBuilder();
        dialects.AddDialect<SqliteDialect>(["sqlite"]);
        var catalog = new ProviderCatalogBuilder();
        catalog.AddProvider(new ProviderRegistration("SQLite", ["sqlite"], "Microsoft.Data.Sqlite",
            () => SqliteFactory.Instance, dialects.Build().Get<SqliteDialect>(), () => new NamedParametrizer(),
            context => new SqliteMapper(context.ConnectionStringBuilder, context.Dialect, context.Parametrizer, context.RootPath)));
        using var service = new DubUrlConnectionService(catalog.Build(), _ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)));
        var error = await Assert.ThrowsAsync<DatabaseConnectionException>(async () => await service.ResolveAsync(Endpoint("sqlite://./test.db")));
        Assert.That(error!.Code, Is.EqualTo(AuthenticationDiagnosticCodes.UnsupportedAuthentication));
        Assert.That(source.Calls, Is.Zero);
    }

    [Test]
    public async Task Provider_open_failure_is_sanitized_and_disposes_the_created_connection()
    {
        var connection = new Mock<DbConnection>();
        connection.Setup(x => x.OpenAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException(Secret));
        connection.SetupProperty(x => x.ConnectionString);
        using var source = new AsyncSource("alice", Secret);
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)), Factory(connection));
        var error = await Assert.ThrowsAsync<DatabaseConnectionException>(async () => await service.OpenAsync(Endpoint(Location)));
        Assert.Multiple(() =>
        {
            Assert.That(error!.Code, Is.EqualTo(AuthenticationDiagnosticCodes.AuthenticationFailed));
            Assert.That(error.EndpointId, Is.EqualTo("orders"));
            Assert.That(error.ToString(), Does.Not.Contain(Secret));
            Assert.That(error.InnerException, Is.Null);
            Assert.That(source.Calls, Is.EqualTo(1));
        });
        connection.Verify(x => x.DisposeAsync(), Times.Once);
    }

    [Test]
    public async Task Credential_source_failure_is_sanitized_and_cancellation_is_propagated()
    {
        using var source = new AsyncSource("alice", Secret) { Error = new InvalidOperationException(Secret + Uri.EscapeDataString(Secret)) };
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)));
        var error = await Assert.ThrowsAsync<DatabaseConnectionException>(async () => await service.OpenAsync(Endpoint(Location)));
        Assert.That(error!.Code, Is.EqualTo(AuthenticationDiagnosticCodes.CredentialResolutionFailed));
        Assert.That(error.ToString(), Does.Not.Contain(Secret).And.Not.Contain(Uri.EscapeDataString(Secret)));
        Assert.That(error.InnerException, Is.Null);
        var classified = new ConnectionAuthenticationException(AuthenticationDiagnosticCodes.CredentialResolutionFailed);
        classified.Data["secret"] = Secret;
        source.Error = classified;
        var url = await service.ResolveAsync(Endpoint(Location));
        var safe = await Assert.ThrowsAsync<ConnectionAuthenticationException>(async () => await url.ConnectAsync());
        Assert.That(safe!.Data, Is.Empty);
        using var cancellation = new CancellationTokenSource();
        source.Error = null;
        source.OnResolve = cancellation.Cancel;
        var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(async () => await service.OpenAsync(Endpoint(Location), cancellation.Token));
        Assert.That(cancelled!.CancellationToken, Is.EqualTo(cancellation.Token));
    }

    [Test]
    public async Task Query_open_failure_has_redacted_endpoint_diagnostics_and_disposes_the_session()
    {
        using var source = new AsyncSource("alice", Secret);
        var connection = new Mock<DbConnection>();
        connection.SetupProperty(x => x.ConnectionString);
        connection.Setup(x => x.OpenAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var command = new Mock<DbCommand>();
        command.SetupAllProperties();
        command.Protected().Setup<Task<DbDataReader>>("ExecuteDbDataReaderAsync", ItExpr.IsAny<CommandBehavior>(), ItExpr.IsAny<CancellationToken>())
            .ThrowsAsync(new ArgumentException(Secret + Uri.EscapeDataString(Secret)));
        connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(command.Object);
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)), Factory(connection));
        var reader = ResourceReaderFactory.Create(options => options.AddDatabase(service));
        var error = await Assert.ThrowsAsync<DatabaseConnectionException>(async () =>
            await reader.OpenAsync(new DataEndpointReadRequest(Endpoint(Location), new DataSchema([new DataField("Id", "integer")]), "orders")));
        Assert.That(error!.Code, Is.EqualTo("database-query-failed"));
        Assert.That(error.EndpointId, Is.EqualTo("orders"));
        Assert.That(error.ToString(), Does.Not.Contain(Secret).And.Not.Contain(Uri.EscapeDataString(Secret)));
        Assert.That(error.InnerException, Is.Null);
        connection.Protected().Verify("Dispose", Times.Once(), new object[] { true });
    }

    [Test]
    public async Task Inference_preserves_safe_source_failure_classification_and_endpoint_identity()
    {
        using var source = new AsyncSource("alice", Secret) { Error = new InvalidOperationException(Secret) };
        var metadata = new Mock<ISchemaMetadataReader>(MockBehavior.Strict);
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)),
            discovery: new SchemaDiscoveryCapability(metadata.Object));
        var url = await service.ResolveAsync(Endpoint(Location));
        var error = await Assert.ThrowsAsync<DatabaseConnectionException>(async () => await new DatabaseDataContractInference().InferAsync(url));
        Assert.That(error!.Code, Is.EqualTo(AuthenticationDiagnosticCodes.CredentialResolutionFailed));
        Assert.That(error.EndpointId, Is.EqualTo("orders"));
        Assert.That(error.ToString(), Does.Not.Contain(Secret));
        Assert.That(error.InnerException, Is.Null);
        Assert.That(source.Calls, Is.EqualTo(1));
        metadata.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Provider_helper_failure_before_taking_the_connection_disposes_it_once()
    {
        using var source = new AsyncSource("alice", Secret);
        var connection = new Mock<DbConnection>();
        connection.SetupProperty(x => x.ConnectionString);
        connection.Setup(x => x.OpenAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)), Factory(connection));
        var url = await service.ResolveAsync(Endpoint(Location));
        var context = RuntimeDatabaseAuthentication.For(url)!;
        var error = await Assert.ThrowsAsync<DatabaseConnectionException>(async () =>
            await context.UseOpenedConnectionAsync(_ => throw new InvalidOperationException(Secret), CancellationToken.None));
        Assert.That(error!.Code, Is.EqualTo("database-operation-failed"));
        Assert.That(error.EndpointId, Is.EqualTo("orders"));
        Assert.That(error.ToString(), Does.Not.Contain(Secret));
        Assert.That(error.InnerException, Is.Null);
        connection.Protected().Verify("Dispose", Times.Once(), new object[] { true });
    }

    [Test]
    public async Task Async_source_is_used_once_for_each_read_inference_deployment_and_bulk_load()
    {
        using var source = new AsyncSource("alice", Secret);
        var connections = new List<Mock<DbConnection>>();
        var command = new Mock<DbCommand>();
        command.SetupAllProperties();
        command.Setup(x => x.ExecuteNonQuery()).Returns(1);
        command.Protected().Setup<Task<DbDataReader>>("ExecuteDbDataReaderAsync", ItExpr.IsAny<CommandBehavior>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() =>
            {
                var table = new DataTable();
                table.Columns.Add("Id", typeof(int));
                table.Rows.Add(42);
                return table.CreateDataReader();
            });
        var factory = new Mock<DbProviderFactory>();
        factory.Setup(x => x.CreateConnectionStringBuilder()).Returns(() => new SqlConnectionStringBuilder());
        factory.Setup(x => x.CreateConnection()).Returns(() =>
        {
            var connection = new Mock<DbConnection>();
            connection.SetupProperty(x => x.ConnectionString);
            connection.Setup(x => x.State).Returns(ConnectionState.Open);
            connection.Setup(x => x.OpenAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(command.Object);
            connections.Add(connection);
            return connection.Object;
        });
        var metadata = new Mock<ISchemaMetadataReader>();
        var coverage = Enum.GetValues<SchemaFeature>().ToDictionary(x => x, _ => MetadataCoverage.Available);
        metadata.Setup(x => x.ReadAsync(It.IsAny<DbConnection>(), It.IsAny<DiscoveryOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemaMetadata([new MetadataTable(new MetadataName("orders"), [new MetadataColumn("Id", 0, DbType.Int32, false)])], coverage, []));
        var bulk = new RecordingBulkProvider();
        using var service = Service(_ => DatabaseRuntimeOptions.ForAuthentication(ConnectionAuthentication.UsernamePassword(source)),
            factory.Object, bulk, new SchemaDiscoveryCapability(metadata.Object));
        var endpoint = Endpoint(Location);
        var url = await service.ResolveAsync(endpoint);
        var readers = ResourceReaderFactory.Create(options => options.AddDatabase(service));
        var provisioner = new DubUrlProvisioner(url, readers);
        var inline = new DataEndpoint("inline", null, EndpointKind.Inline, null,
            new InlineLocation(new[] { new Dictionary<string, object?> { ["Id"] = 42 } }));
        var asset = new DataAsset("orders", "orders", "orders", null, AssetKind.Table,
            new DataSchema([new DataField("Id", "integer")]), [new EndpointBinding(inline.Id)]);
        var contract = new DataContract(new("example"), new(), [asset], [inline], new());
        var plan = provisioner.PlanSchema(contract);
        Assert.That(source.Calls, Is.Zero);
        Assert.That(() => provisioner.DeploySchema(plan), Throws.TypeOf<DatabaseConnectionException>()
            .With.Property("Code").EqualTo(AuthenticationDiagnosticCodes.SynchronousCredentialsRequired));
        Assert.That(source.Calls, Is.Zero);
        Assert.That(plan.ToString(), Does.Not.Contain(Secret));
        using (var reader = await readers.OpenAsync(new DataEndpointReadRequest(endpoint, asset.Schema, "orders")))
        {
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetInt32(0), Is.EqualTo(42));
        }
        var inferred = await new DatabaseDataContractInference(new DatabaseDataContractInferenceOptions
        {
            DiscoveryOptions = new DiscoveryOptions { Features = [SchemaFeature.Tables, SchemaFeature.Columns], AllowPartial = true }
        }).InferAsync(url);
        var inferredContract = inferred.RequireContract();
        Assert.That(inferredContract.Endpoints.Single().Location.ToString(), Does.Not.Contain(Secret).And.Not.Contain(Uri.EscapeDataString(Secret)));
        Assert.That(JsonSerializer.Serialize(inferredContract), Does.Not.Contain(Secret).And.Not.Contain(Uri.EscapeDataString(Secret)));
        await provisioner.DeploySchemaAsync(plan);
        Assert.That(await provisioner.LoadDataAsync(contract), Is.Empty);
        Assert.Multiple(() =>
        {
            Assert.That(source.Calls, Is.EqualTo(4));
            Assert.That(connections, Has.Count.EqualTo(4));
            Assert.That(bulk.Rows, Is.EqualTo(1));
            Assert.That(source.Disposed, Is.False);
        });
        foreach (var connection in connections)
        {
            Assert.That(new SqlConnectionStringBuilder(connection.Object.ConnectionString).Password, Is.EqualTo(Secret));
            connection.Verify(x => x.Open(), Times.Never);
            connection.Verify(x => x.OpenAsync(It.IsAny<CancellationToken>()), Times.Once);
            connection.Protected().Verify("Dispose", Times.Once(), new object[] { true });
        }
    }

    private static DataEndpoint Endpoint(string url) => new("orders", null, EndpointKind.Database, "production", new ConnectionLocation("mssql", ConnectionUrl: url));

    private static DubUrlConnectionService Service(Func<DataEndpoint, DatabaseRuntimeOptions?> runtime, DbProviderFactory? factory = null,
        IBulkCopyProvider? bulk = null, SchemaDiscoveryCapability? discovery = null)
    {
        var dialects = new DialectRegistryBuilder();
        dialects.AddDialect<TSqlDialect>(["mssql"]);
        var catalog = new ProviderCatalogBuilder();
        var registration = new ProviderRegistration("SQL Server", ["mssql"], "Microsoft.Data.SqlClient",
            () => factory ?? SqlClientFactory.Instance, dialects.Build().Get<TSqlDialect>(), () => new NamedParametrizer(),
            context => new MsSqlServerMapper(context.ConnectionStringBuilder, context.Dialect, context.Parametrizer)) { BulkCopyProvider = bulk };
        if (discovery is not null) registration.WithCapabilities(discovery);
        catalog.AddProvider(registration);
        return new(catalog.Build(), runtime);
    }

    private static DbProviderFactory Factory(Mock<DbConnection> connection)
    {
        var factory = new Mock<DbProviderFactory>();
        factory.Setup(x => x.CreateConnection()).Returns(connection.Object);
        factory.Setup(x => x.CreateConnectionStringBuilder()).Returns(() => new SqlConnectionStringBuilder());
        return factory.Object;
    }

    private sealed class AsyncSource(string? username, string? password) : IUsernamePasswordCredentialSource, IDisposable
    {
        private int _calls;
        public int Calls => _calls;
        public string? Password { get; set; } = password;
        public Exception? Error { get; set; }
        public Action? OnResolve { get; set; }
        public bool Disposed { get; private set; }

        public async ValueTask<UsernamePasswordCredentials> ResolveAsync(AuthenticationContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await Task.Yield();
            OnResolve?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Error is not null) throw Error;
            return new(username, Password);
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingBulkProvider : IBulkCopyProvider
    {
        public int Rows { get; private set; }
        public IBulkCopyEngine Create(ConnectionUrl connection, IBulkCopyDependencyResolver dependencies) => new Engine(this, connection);
        private sealed class Engine(RecordingBulkProvider provider, ConnectionUrl connection) : IBulkCopyEngine
        {
            public void Write(string tableName, IDataReader reader)
            {
                using var opened = connection.Open();
                while (reader.Read()) provider.Rows++;
            }
            public void Dispose() { }
        }
    }
}
