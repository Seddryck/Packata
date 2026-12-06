using System.Data;
using System.Globalization;
using DubUrl.Provider.PostgreSql.Sql;
using DubUrl.Querying.Dialects;
using DubUrl.Schema;
using Packata.Core.Contracts;
using Packata.Core.Provisioning;
using RelationalPartitionLayout = DubUrl.Schema.PartitionLayout;

namespace Packata.Provisioners.Database;

internal sealed record ResolvedPartitionPolicy(DataAsset Asset, DatabaseObjectName Parent, RelationalPartitionLayout Layout,
    IReadOnlySet<string> Fields);

internal static class RelationalPartitionPlanning
{
    internal const string Path = "$.partitionPolicy";

    internal static PgsqlDialect Qualify(IDialect dialect, RelationalPartitionPolicy policy)
    {
        if (policy.Version != 1)
            throw Invalid("version", "Partition policy version must be 1.");
        if (policy.Engine != "postgresql" || policy.ServerMajorVersion != 17 || !IsPostgreSql(dialect))
            throw Invalid("engine", "Partition planning requires the PostgreSQL 17 target and PostgreSQL dialect.");
        if (policy.Strategy != "range")
            throw Invalid("strategy", "PostgreSQL 17 is qualified for the range strategy only.");

        // Connector packs can load the same PostgreSQL dialect in a separate assembly context.
        // Plan through Packata's bundled, version-qualified provider in that case.
        var postgres = dialect as PgsqlDialect ?? (PgsqlDialect)OfflineSqlDialects.Resolve(policy.Engine);
        return postgres.WithServerVersion(new Version(17, 0));
    }

    private static bool IsPostgreSql(IDialect dialect)
    {
        var type = dialect.GetType();
        var expected = typeof(PgsqlDialect);
        return type.FullName == expected.FullName && type.Assembly.GetName().Name == expected.Assembly.GetName().Name;
    }

    internal static ResolvedPartitionPolicy Resolve(RelationalPartitionPolicy policy, IReadOnlyList<DataAsset> assets,
        IReadOnlyDictionary<DataAsset, DatabaseObjectName> identities)
    {
        var (asset, identity) = ResolveAsset(policy.Asset, assets, identities);
        if (policy.DropIfExists && assets.Count != 1)
            throw Invalid("dropIfExists", "Select only the partitioned asset when replacing its table.");

        var parent = ParentIdentity(policy, identity);
        var fields = ResolveFields(policy, asset.Schema!.Fields);
        return new(asset, parent, BuildLayout(policy, fields),
            fields.Select(field => field.Name).ToHashSet(StringComparer.Ordinal));
    }

    private static (DataAsset Asset, DatabaseObjectName Identity) ResolveAsset(string assetId,
        IReadOnlyList<DataAsset> assets, IReadOnlyDictionary<DataAsset, DatabaseObjectName> identities)
    {
        var selected = assets.Where(asset => asset.Id == assetId).Take(2).ToArray();
        if (selected is not [var asset] || !identities.TryGetValue(asset, out var identity))
            throw Invalid("asset", "Select one eligible asset by its exact canonical ID.");
        if (asset.Kind != AssetKind.Table && !IsTabularResource(asset))
            throw Invalid("asset", "A partition policy applies to a table or a tabular Data Package resource.");
        return (asset, identity);
    }

    private static bool IsTabularResource(DataAsset asset)
        => asset.Kind is AssetKind.File or AssetKind.Unknown && asset.Extensions.TryGetNamespace("datapackage", out _);

    private static RelationalPartitionLayout BuildLayout(RelationalPartitionPolicy policy, IReadOnlyList<DataField> fields)
    {
        if (policy.Partitions is not { Count: > 0 })
            throw Invalid("partitions", "Declare at least one named partition.");
        if (policy.SupportObjects is null)
            throw Invalid("supportObjects", "Support objects must be an array.");

        return new(PartitionStrategy.Range, fields.Select(field => field.PhysicalName ?? field.Name),
            policy.Partitions.Select(ReadPartition), policy.SupportObjects.Select(ReadSupport));
    }

    private static DatabaseObjectName ParentIdentity(RelationalPartitionPolicy policy, DatabaseObjectName identity)
    {
        if (policy.Schema is not null && (string.IsNullOrWhiteSpace(policy.Schema)
            || (identity.Schema is not null && identity.Schema != policy.Schema)))
            throw Invalid("schema", "The policy schema must be nonempty and agree with the resolved contract schema.");

        return new(identity.Name, identity.Schema ?? policy.Schema
            ?? throw Invalid("schema", "Declare the parent schema in the endpoint or policy."), identity.Database, identity.Catalog);
    }

    private static DataField[] ResolveFields(RelationalPartitionPolicy policy, IReadOnlyList<DataField> fields)
    {
        if (policy.Keys is not { Count: > 0 } || policy.Keys.Any(string.IsNullOrWhiteSpace)
            || policy.Keys.Distinct(StringComparer.Ordinal).Count() != policy.Keys.Count)
            throw Invalid("keys", "Supply distinct canonical field names in partition-key order.");

        var positions = new HashSet<int>();
        var declarations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (field.PartitionKey is { } declaration)
                ValidateDeclaration(field.Name, declaration, policy.Keys, declarations, positions);
        }

        if (declarations.Count > 0 && !declarations.SetEquals(policy.Keys))
            throw Invalid("keys", "The policy key set must match the source's declared partition fields.");

        return policy.Keys.Select(name => FindField(fields, name)).ToArray();
    }

    private static DataField FindField(IReadOnlyList<DataField> fields, string name)
    {
        var matches = fields.Where(field => field.Name == name).Take(2).ToArray();
        if (matches is not [var field])
            throw Invalid("keys", $"Partition key '{name}' must identify one top-level canonical field.");
        if (field.Children.Count > 0 || field.Items is not null || field.Map is not null)
            throw Invalid("keys", $"Partition key '{name}' must identify a scalar field.");
        return field;
    }

    private static void ValidateDeclaration(string field, PartitionKeyDeclaration declaration, IReadOnlyList<string> keys,
        HashSet<string> declarations, HashSet<int> positions)
    {
        var active = declaration.IsPartitionKey == true;
        if (!IsValidPosition(declaration.Position, active))
            throw DeclarationError(declaration, $"Field '{field}' has contradictory partition metadata.");
        if (declaration.IsPartitionKey == false && keys.Contains(field, StringComparer.Ordinal))
            throw DeclarationError(declaration, $"Field '{field}' is explicitly excluded from the partition key.");
        if (!active)
            return;

        if (!declarations.Add(field))
            throw DeclarationError(declaration, $"Partition field '{field}' is ambiguous.");
        if (declaration.Position is int ordinal)
            ValidateOrdinal(field, declaration, keys, positions, ordinal);
    }

    private static bool IsValidPosition(int? position, bool active)
        => position switch
        {
            null => true,
            -1 => !active,
            > 0 => active,
            _ => false
        };

    private static void ValidateOrdinal(string field, PartitionKeyDeclaration declaration, IReadOnlyList<string> keys,
        HashSet<int> positions, int ordinal)
    {
        if (!positions.Add(ordinal) || ordinal > keys.Count || keys[ordinal - 1] != field)
            throw DeclarationError(declaration, $"Partition position {ordinal} on field '{field}' conflicts with the policy order.");
    }

    private static TablePartition ReadPartition(RelationalPartition partition, int index)
    {
        var path = $"partitions[{index}]";
        if (partition is null)
            throw Invalid(path, "A named partition declaration is required.");
        PartitionBounds bounds = partition switch
        {
            { Kind: "default", Lower: null, Upper: null } => new DefaultPartitionBounds(),
            { Kind: "range", Lower: { Count: > 0 } lower, Upper: { Count: > 0 } upper } => new RangePartitionBounds(
                new PartitionTuple(lower.Select((value, ordinal) => ReadValue(value, $"{path}.lower[{ordinal}]"))),
                new PartitionTuple(upper.Select((value, ordinal) => ReadValue(value, $"{path}.upper[{ordinal}]")))),
            _ => throw Invalid(path, "A range needs both bound tuples. A default partition has no bounds.")
        };
        return new(ReadIdentity(partition.Name, partition.Schema, path), bounds);
    }

    private static object ReadValue(RelationalPartitionValue value, string path)
    {
        return value switch
        {
            { Type: "minimum", Value: null } => PartitionInfinity.Minimum,
            { Type: "maximum", Value: null } => PartitionInfinity.Maximum,
            { Type: "integer", Value: { } raw } when long.TryParse(raw, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var number) => number,
            { Type: "date", Value: { } raw } when DateTime.TryParseExact(raw, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) => date,
            _ => throw Invalid(path, "Use a signed integer, yyyy-MM-dd date, minimum or maximum.")
        };
    }

    private static PartitionSupportObject ReadSupport(RelationalPartitionSupport support, int index)
    {
        var path = $"supportObjects[{index}]";
        if (support is null || string.IsNullOrWhiteSpace(support.Kind))
            throw Invalid(path, "A support object must declare its kind and ownership.");
        var ownership = support.Ownership switch
        {
            "external" => PartitionSupportOwnership.External,
            "shared" => PartitionSupportOwnership.Shared,
            "table-owned" => PartitionSupportOwnership.TableOwned,
            _ => throw Invalid(path + ".ownership", "Select external, shared or table-owned ownership.")
        };
        return new(ReadIdentity(support.Name, support.Schema, path), support.Kind, ownership);
    }

    private static DatabaseObjectName ReadIdentity(string name, string schema, string path)
        => string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(schema)
            ? throw Invalid(path, "Declare separate nonempty name and schema components.")
            : new(name, schema);

    internal static DbType? QualifiedKeyType(DataField field) => field.PhysicalType?.Trim().ToLowerInvariant() switch
    {
        "int2" or "smallint" => DbType.Int16,
        "int" or "int4" or "integer" => DbType.Int32,
        "int8" or "bigint" => DbType.Int64,
        "date" => DbType.Date,
        _ => null
    };

    private static RelationalPartitionException Invalid(string property, string message) => new($"{Path}.{property}", message);

    private static RelationalPartitionException DeclarationError(PartitionKeyDeclaration declaration, string message)
        => new(declaration.SourcePath is { } path ? $"{path}/partitionKeyPosition" : $"{Path}.keys", message);
}

internal sealed class RelationalPartitionException(string sourcePath, string message) : ArgumentException(message)
{
    internal string SourcePath { get; } = sourcePath;
}
