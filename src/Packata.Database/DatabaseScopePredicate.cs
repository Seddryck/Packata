using System.Data;
using DubUrl.Querying.Parametrizing;
using Packata.Core.Execution;

namespace Packata.Database;

/// <summary>Renders a canonical scope with provider-quoted identifiers and bound values.</summary>
public static class DatabaseScopePredicate
{
    public static string Bind(BoundRuleScope scope, IDbCommand command, DatabaseConnectionSession session)
    {
        var column = session.RenderIdentifier(scope.PhysicalColumn);
        var parameters = session.CreateParametrizer();
        var value = scope.First.ToObject();
        if (value is DateTimeOffset start)
        {
            if (session.UsesSqlite) column = SqliteUnixTicks(column);
            AddTimestamp("p1", start);
            if (scope.End?.ToObject() is DateTimeOffset end)
            {
                AddTimestamp("p2", end);
                return $"{column} >= {parameters.GetPlaceholder(1)} AND {column} < {parameters.GetPlaceholder(2)}";
            }
        }
        else
        {
            var parameter = value switch
            {
                string text => (DubUrlParameter)new DubUrlParameterStringUnicode("p1", text),
                long integer => new DubUrlParameterBigInt("p1", integer),
                decimal number => new DubUrlParameterDecimal("p1", 0, 0, number),
                double number => new DubUrlParameterDouble("p1", number),
                bool flag => new DubUrlParameterBoolean("p1", flag),
                DateOnly date => new DubUrlParameterDate("p1", date),
                TimeOnly time => new DubUrlParameterTime("p1", time),
                _ => throw new NotSupportedException("The database cannot bind the declared scope parameter type.")
            };
            var bound = parameters.CreateParameter(command, parameter);
            if (value is string textValue) bound.Size = textValue.Length;
            command.Parameters.Add(bound);
        }
        return $"{column} = {parameters.GetPlaceholder(1)}";

        void AddTimestamp(string name, DateTimeOffset value)
        {
            DubUrlParameter parameter = session.UsesSqlite
                ? new DubUrlParameterBigInt(name, value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks)
                : new DubUrlParameterDateTimeOffset(name, value.ToUniversalTime());
            command.Parameters.Add(parameters.CreateParameter(command, parameter));
        }
    }

    public static string SqliteUnixTicks(string timestamp)
    {
        // SQLite text may contain different offsets. Convert whole seconds first and keep the
        // fractional ticks separate because SQLite's built-in date functions round fractions.
        var isUtc = $"substr({timestamp}, -1) = 'Z'";
        var offset = $"CASE WHEN {isUtc} THEN 'Z' ELSE substr({timestamp}, -6) END";
        var offsetLength = $"CASE WHEN {isUtc} THEN 1 ELSE 6 END";
        var seconds = $"strftime('%s', substr({timestamp}, 1, 19) || ({offset}))";
        var fraction = $"substr({timestamp}, 21, length({timestamp}) - 20 - ({offsetLength}))";
        var ticks = $"CASE WHEN substr({timestamp}, 20, 1) = '.' THEN CAST(substr({fraction} || '0000000', 1, 7) AS INTEGER) ELSE 0 END";
        return $"({seconds} * {TimeSpan.TicksPerSecond} + ({ticks}))";
    }
}
