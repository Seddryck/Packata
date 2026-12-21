using DubUrl;

namespace Packata.Database;

/// <summary>A prepared ordinary database query, with its configured connection and no open resources.</summary>
public sealed record DatabaseQueryEndpoint(ResolvedDatabaseConnectionUrl Connection, string Query);
