using System.Data;
using System.Data.Common;
using DubUrl.Querying.Parametrizing;
using Packata.Database;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.Core.Execution;

namespace Packata.ResourceReaders.Database.Providers;

internal sealed class DatabaseReaderProvider : IDataEndpointReaderProvider, IDataEndpointReadCapabilities
{
    private readonly IDatabaseConnectionService _connections;
    private readonly IConnectorAvailabilityService? _availability;
    public DatabaseReaderProvider(IDatabaseConnectionService connections, IConnectorAvailabilityService? availability = null)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _availability = availability;
    }
    public bool CanHandle(DataEndpointReadRequest request, ResolvedDataFormat format) =>
        request.Endpoint.Location is ConnectionLocation;

    public bool SupportsTimestampWindow => true;
    public bool SupportsRuleScope => true;

    public async ValueTask<T?> GetCapabilityAsync<T>(DataEndpointReadRequest request, CancellationToken cancellationToken = default)
        where T : class
    {
        if (typeof(T) != typeof(DatabaseQueryEndpoint) || _connections is not IDatabaseEndpointConnectionResolver resolver
            || !request.IsOrdinaryRead())
            return null;
        var endpoint = await PrepareEndpointAsync(request.Endpoint, cancellationToken).ConfigureAwait(false);
        var table = request.AssetPath ?? OptionString(endpoint.Format, "table");
        if (string.IsNullOrWhiteSpace(table))
            throw new ArgumentException("A database read requires a nonempty asset path or table format option.");
        if (await resolver.ResolveAsync(endpoint, cancellationToken).ConfigureAwait(false) is not ResolvedDatabaseConnectionUrl connection)
            return null;
        var tableName = RenderTableName(endpoint, table, connection.RenderIdentifier);
#pragma warning disable S2077 // Every object identifier segment is quoted by the selected provider.
        return new DatabaseQueryEndpoint(connection, $"SELECT * FROM {tableName}") as T;
#pragma warning restore S2077
    }
    public async ValueTask<IDataReader> OpenAsync(ReaderOpenContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var endpoint = context.Endpoint;
        var table = context.Request.AssetPath ?? OptionString(endpoint.Format, "table");
        if (string.IsNullOrWhiteSpace(table))
            throw new ArgumentException("A database read requires a nonempty asset path or table format option.", nameof(endpoint));
        var window = ValidateTimestampWindow(context);
        endpoint = await PrepareEndpointAsync(endpoint, cancellationToken).ConfigureAwait(false);
        var session = await _connections.OpenAsync(endpoint, cancellationToken).ConfigureAwait(false);
        var connection = session.Connection;
        IDbCommand? command = null;
        try
        {
            command = connection.CreateCommand();
            command.CommandText = BuildQuery(endpoint, table, command, session, window, context.Request.Scope);
            return await ExecuteOwnedReaderAsync(command, connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            DisposeFailedQuery(command, session);
            if (error is OperationCanceledException cancellation && session.UsesRuntimeAuthentication)
                throw new OperationCanceledException(cancellation.CancellationToken);
            if (error is OperationCanceledException or DatabaseConnectionException
                || (error is ArgumentException && !session.UsesRuntimeAuthentication)) throw;
            throw new DatabaseConnectionException("database-query-failed",
                "The database query failed. Check the bound table, namespace, server permissions and connectivity.") { EndpointId = endpoint.Id };
        }
    }

    private static TimestampWindowRead? ValidateTimestampWindow(ReaderOpenContext context)
    {
        var window = context.Request.TimestampWindow;
        if (window is not null && (window.Start > window.End || string.IsNullOrWhiteSpace(window.TimestampField)
            || window.Columns is not { Count: > 0 } || window.Columns.Any(string.IsNullOrWhiteSpace)))
        {
            throw new ArgumentException("A timestamp window requires ordered bounds, a timestamp field, and projected columns.", nameof(context));
        }
        return window;
    }

    private static void DisposeFailedQuery(IDbCommand? command, DatabaseConnectionSession session)
    {
        try
        {
            try { command?.Dispose(); }
            finally { session.Connection.Dispose(); }
        }
        catch when (session.UsesRuntimeAuthentication) { /* Provider cleanup errors can contain credentials. */ }
    }

    private async ValueTask<DataEndpoint> PrepareEndpointAsync(DataEndpoint endpoint, CancellationToken cancellationToken)
    {
        if (_availability is null) return endpoint;
        var location = (ConnectionLocation)endpoint.Location;
        var url = DatabaseEndpointResolver.BuildConnectionUrl(location);
        var scheme = new Uri(url).Scheme;
        var resolvedScheme = await _availability.EnsureAvailableAsync(scheme, cancellationToken).ConfigureAwait(false);
        if (scheme.Equals(resolvedScheme, StringComparison.OrdinalIgnoreCase)) return endpoint;
        return endpoint with { Location = location with { Scheme = resolvedScheme,
            ConnectionUrl = location.ConnectionUrl is null ? null : resolvedScheme + url[url.IndexOf("://", StringComparison.Ordinal)..] } };
    }

    private static string BuildQuery(DataEndpoint endpoint, string table, IDbCommand command,
        DatabaseConnectionSession session, TimestampWindowRead? window, BoundRuleScope? scope)
    {
        var renderIdentifier = session.RenderIdentifier;
        var tableName = RenderTableName(endpoint, table, renderIdentifier);
#pragma warning disable S2077 // Every object identifier segment is quoted by the provider.
        if (scope is not null)
            return $"SELECT * FROM {tableName} WHERE {DatabaseScopePredicate.Bind(scope, command, session)}";
        if (window is null)
            return $"SELECT * FROM {tableName}";
#pragma warning restore S2077

        var projection = string.Join(", ", window.Columns.Select(renderIdentifier));
        var timestamp = renderIdentifier(window.TimestampField);
        var parameters = session.CreateParametrizer();
        if (session.UsesSqlite)
        {
            timestamp = DatabaseScopePredicate.SqliteUnixTicks(timestamp);
            AddParameter(new DubUrlParameterBigInt("p1", window.Start.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks));
            AddParameter(new DubUrlParameterBigInt("p2", window.End.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks));
        }
        else
        {
            AddParameter(new DubUrlParameterDateTimeOffset("p1", window.Start.ToUniversalTime()));
            AddParameter(new DubUrlParameterDateTimeOffset("p2", window.End.ToUniversalTime()));
        }

        // Keep unknown timestamps visible to the caller so they cannot silently hide incomplete observations.
#pragma warning disable S2077 // Identifiers are rendered by the provider and window bounds are bound as parameters.
        return $"SELECT {projection} FROM {tableName} WHERE ({timestamp} >= {parameters.GetPlaceholder(1)} AND {timestamp} < {parameters.GetPlaceholder(2)}) OR {timestamp} IS NULL";
#pragma warning restore S2077

        void AddParameter(DubUrlParameter parameter) => command.Parameters.Add(parameters.CreateParameter(command, parameter));
    }

    private static async ValueTask<IDataReader> ExecuteOwnedReaderAsync(IDbCommand command, IDbConnection connection,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reader = command is DbCommand asyncCommand
            ? await asyncCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)
            : command.ExecuteReader();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new OwnedDatabaseReader(reader, command, connection);
        }
        catch { reader.Dispose(); throw; }
    }

    private static string RenderTableName(DataEndpoint endpoint, string table, Func<string, string> renderIdentifier)
    {
        var ns = ((ConnectionLocation)endpoint.Location).Namespace ?? OptionString(endpoint.Format, "namespace");
        var identifiers = new[] { OptionString(endpoint.Format, "catalog"),
            OptionString(endpoint.Format, "databaseQualifier"), ns, table }
            .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => renderIdentifier(value!));
        return string.Join('.', identifiers);
    }

    private static string? OptionString(DataFormat? format, string name) =>
        format?.Options.TryGetValue(name, out var value) == true ? value?.ToString() : null;
}
