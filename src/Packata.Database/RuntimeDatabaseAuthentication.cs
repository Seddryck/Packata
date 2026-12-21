using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using DubUrl;
using DubUrl.Authentication;
using DubUrl.BulkCopy;
using DubUrl.Mapping;
using DubUrl.Querying.Dialects;
using DubUrl.Querying.Parametrizing;
using Microsoft.Data.SqlClient;

namespace Packata.Database;

/// <summary>Authentication context associated with a host-resolved connection location.</summary>
public sealed class RuntimeDatabaseAuthentication
{
    private static readonly ConditionalWeakTable<ConnectionUrl, RuntimeDatabaseAuthentication> Contexts = new();
    private readonly ConnectionUrl _connection;
    private readonly ISchemeRegistry _registry;
    private readonly string? _endpointId;

    internal RuntimeDatabaseAuthentication(ConnectionUrl connection, ISchemeRegistry registry, string? endpointId)
        => (_connection, _registry, _endpointId) = (connection, registry, endpointId);

    internal static ConnectionUrl Attach(string url, ISchemeRegistry registry, ConnectionAuthentication authentication, string? endpointId)
    {
        if (authentication.Kind == ConnectionAuthenticationKind.UsernamePassword)
            authentication = new AccountAuthenticationGuard(authentication);
        var connection = new ConnectionUrl(url, registry).WithAuthentication(authentication);
        try { connection.ValidateAuthentication(); }
        catch (ConnectionAuthenticationException error) { throw Failure(error, endpointId); }
        catch { throw Failure(new(AuthenticationDiagnosticCodes.AuthenticationFailed), endpointId); }
        Contexts.Add(connection, new RuntimeDatabaseAuthentication(connection, registry, endpointId));
        return connection;
    }

    public static RuntimeDatabaseAuthentication? For(ConnectionUrl connection)
        => Contexts.TryGetValue(connection, out var context) ? context : null;

    public DatabaseConnectionException Failure(ConnectionAuthenticationException error) => Failure(error, _endpointId);

    internal static DatabaseConnectionException Failure(ConnectionAuthenticationException error, string? endpointId)
        => new(error.Code, new ConnectionAuthenticationException(error.Code).Message) { EndpointId = endpointId };

    /// <summary>Runs a provider helper through an asynchronously opened, single-use connection.</summary>
    /// <remarks>The helper must obtain and dispose the connection through a single call to Open.</remarks>
    public async Task UseOpenedConnectionAsync(Action<ConnectionUrl> operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        try
        {
            using var single = new SingleOpenedConnectionUrl(_connection, _registry,
                await _connection.OpenAsync(cancellationToken).ConfigureAwait(false));
            cancellationToken.ThrowIfCancellationRequested();
            operation(single);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { throw new OperationCanceledException(cancellationToken); }
        catch (ConnectionAuthenticationException error) { throw Failure(error); }
        catch { throw OperationFailure(); }
    }

    /// <summary>Runs a provider helper using the synchronous authentication capability.</summary>
    public void Execute(Action<ConnectionUrl> operation)
    {
        try { operation(_connection); }
        catch (ConnectionAuthenticationException error) { throw Failure(error); }
        catch { throw OperationFailure(); }
    }

    private DatabaseConnectionException OperationFailure()
        => new("database-operation-failed", "The database operation failed. Check the provider, server permissions and connectivity.")
        { EndpointId = _endpointId };

    // DubUrl#1937: the released SQL Server mapper can choose integrated authentication
    // for an empty account, and the native embedded database mappers ignore account credentials.
    // Preserve DubUrl's credential conflict and mapping rules, and reject those unsafe routes.
    private sealed class AccountAuthenticationGuard(ConnectionAuthentication strategy) : ConnectionAuthentication
    {
        public override ConnectionAuthenticationKind Kind => strategy.Kind;
        public override void ValidateContext(AuthenticationContext context)
        {
            strategy.ValidateContext(context);
            if (context.ProviderInvariantName is "Microsoft.Data.Sqlite" or "DuckDB.NET.Data" or "DubUrl.Provider.DuckDb.Adbc")
                throw new ConnectionAuthenticationException(AuthenticationDiagnosticCodes.UnsupportedAuthentication);
        }

        public override UsernamePasswordCredentials? Resolve(AuthenticationContext context)
        {
            try { return strategy.Resolve(context); }
            catch (ConnectionAuthenticationException error) { throw new ConnectionAuthenticationException(error.Code); }
        }

        public override async ValueTask<UsernamePasswordCredentials?> ResolveAsync(AuthenticationContext context,
            CancellationToken cancellationToken = default)
        {
            try { return await strategy.ResolveAsync(context, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException error) { throw new OperationCanceledException(error.CancellationToken); }
            catch (ConnectionAuthenticationException error) { throw new ConnectionAuthenticationException(error.Code); }
        }

        public override void Configure(DbConnection connection, AuthenticationContext context)
        {
            strategy.Configure(connection, context);
            ValidateMappedAuthentication(connection, context);
        }

        public override async ValueTask ConfigureAsync(DbConnection connection, AuthenticationContext context,
            CancellationToken cancellationToken = default)
        {
            await strategy.ConfigureAsync(connection, context, cancellationToken).ConfigureAwait(false);
            ValidateMappedAuthentication(connection, context);
        }

        private static void ValidateMappedAuthentication(DbConnection connection, AuthenticationContext context)
        {
            if (context.ProviderInvariantName != "Microsoft.Data.SqlClient") return;
            try
            {
                if (new SqlConnectionStringBuilder(connection.ConnectionString).IntegratedSecurity)
                    throw new ConnectionAuthenticationException(AuthenticationDiagnosticCodes.UnsupportedAuthentication);
            }
            catch (ArgumentException) { throw new ConnectionAuthenticationException(AuthenticationDiagnosticCodes.AuthenticationFailed); }
        }
    }

    private sealed class SingleOpenedConnectionUrl(ConnectionUrl source, ISchemeRegistry registry,
        DbConnection connection) : ConnectionUrl(source.Url, registry), IDisposable
    {
        private DbConnection? _connection = connection;
        public override IDialect Dialect => source.Dialect;
        public override IConnectivity Connectivity => source.Connectivity;
        public override IParametrizer Parametrizer => source.Parametrizer;
        public override IBulkCopyProvider? BulkCopyProvider => source.BulkCopyProvider;

        public override IDbConnection Open() => Interlocked.Exchange(ref _connection, null)
            ?? throw new InvalidOperationException("The operation already obtained its connection.");
        public override IDbConnection Connect()
            => throw new NotSupportedException("The operation requires an opened connection.");
        public void Dispose() => Interlocked.Exchange(ref _connection, null)?.Dispose();
    }
}
