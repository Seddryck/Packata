using DubUrl.Querying.Dialects;
using DubUrl.Schema;
using DubUrl.Schema.Builders;
using DubUrl.Schema.Constraints;
using Packata.Core;
using Packata.Core.Contracts;
using Packata.Core.Provisioning;
using DefaultKind = Packata.Core.Contracts.ColumnDefaultKind;
namespace Packata.Provisioners.Database;
/// <summary>Pure metadata planning; no connection, capability probe, credential source, reader or deployer.</summary>
public sealed class RelationalSchemaPlanner(IDialect dialect, SchemaScriptRenderer? renderer = null, DbTypeMapper? mapper = null)
{
    private IDialect Dialect { get; } = dialect;
    private SchemaScriptRenderer ScriptRenderer { get; } = renderer ?? new(dialect);
    private DbTypeMapper DbTypeMapper { get; } = mapper ?? new();
    public IReadOnlyList<ProvisioningDiagnostic> ValidateCapabilities(IReadOnlyList<DataAsset> assets,
        ContractProvisioningOptions? options = null)
        => RelationalDdlCapabilities.For(Dialect).Validate(Dialect, assets, options ?? new());
    private sealed record ColumnMappingContext(DataAsset Asset, ContractProvisioningOptions Options,
        bool HasPrimaryKey, bool PrimaryKeyIsValid, IReadOnlyCollection<string> PrimaryKeyColumns,
        IReadOnlySet<string>? PartitionFields,
        ICollection<ProvisioningDiagnostic> Diagnostics);

    private sealed record TableConstraintMappingContext(DataAsset Asset, DataContract Contract,
        IReadOnlyDictionary<DataAsset, DatabaseObjectName> Identities, ContractProvisioningOptions Options,
        bool HasPrimaryKey, bool PrimaryKeyIsValid, string[] PrimaryKeyColumns);

    public SchemaProvisioningPlan PlanSchema(DataContract contract,
        ContractProvisioningOptions? options = null, string? assetId = null, CancellationToken cancellationToken = default,
        IReadOnlyList<DataAsset>? referencedAssets = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new();
        if (options.PartitionPolicy is not { } policy)
            return PlanCore(contract, options, assetId, cancellationToken, referencedAssets);

        try
        {
            var qualified = RelationalPartitionPlanning.Qualify(Dialect, policy);
            var creation = policy.DropIfExists ? SchemaCreationOptions.DropIfExists : SchemaCreationOptions.None;
            var planner = new RelationalSchemaPlanner(qualified, new(qualified, creation), DbTypeMapper);
            return planner.PlanCore(contract, options, assetId, cancellationToken, referencedAssets);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            return new(string.Empty,
            [
                new("PROV009", policy.Asset ?? "*", error.Message)
                {
                    SourcePath = (error as RelationalPartitionException)?.SourcePath ?? RelationalPartitionPlanning.Path
                }
            ]);
        }
    }

    private SchemaProvisioningPlan PlanCore(DataContract contract, ContractProvisioningOptions options,
        string? assetId, CancellationToken cancellationToken, IReadOnlyList<DataAsset>? referencedAssets)
    {
        var assets = SelectAssets(contract, assetId);
        var diagnostics = ValidateCapabilities(assets, options).ToList();
        if (diagnostics.Any(IsDdlFailure))
            return new(string.Empty, diagnostics);

        ReportCommentSupport(contract, options, diagnostics);
        var schema = MapSchema(contract, assets, referencedAssets ?? [], options, diagnostics, cancellationToken);
        if (schema is null)
            return new(string.Empty, diagnostics);

        cancellationToken.ThrowIfCancellationRequested();
        return options.PartitionPolicy is not null
            ? RenderPartitionPlan(schema, diagnostics, cancellationToken)
            : RenderScript(schema, diagnostics, cancellationToken);
    }

    private static IReadOnlyList<DataAsset> SelectAssets(DataContract contract, string? assetId)
    {
        if (assetId is null)
            return contract.Assets;

        var assets = contract.Assets.Where(asset => asset.Id == assetId).ToArray();
        return assets.Length == 1 ? assets : throw new ArgumentException("Select an unambiguous eligible asset ID.");
    }

    private Schema? MapSchema(DataContract contract, IReadOnlyList<DataAsset> assets, IReadOnlyList<DataAsset> referencedAssets,
        ContractProvisioningOptions options, List<ProvisioningDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        var metadata = contract with { Assets = [.. assets, .. referencedAssets] };
        var identities = ResolveIdentities(metadata, metadata.Assets, diagnostics, options, cancellationToken);
        var partition = ResolvePartition(options.PartitionPolicy, assets, identities);
        Func<ProvisioningDiagnostic, bool> blocksPlan = partition is null ? IsDdlFailure : IsPartitionDdlFailure;
        var tables = assets.Where(identities.ContainsKey).Select(asset =>
            Map(asset, identities[asset], metadata, identities, options, diagnostics,
                partition?.Asset == asset ? partition : null).Build()).ToArray();
        if (diagnostics.Any(blocksPlan))
            return null;

        var selected = tables.Select(table => table.Identity.Key).ToHashSet(StringComparer.Ordinal);
        var references = ReferenceTables(referencedAssets, metadata, identities, selected, options, diagnostics);
        return partition is not null && diagnostics.Any(blocksPlan) ? null : new(tables, [], [], references);
    }

    private static ResolvedPartitionPolicy? ResolvePartition(RelationalPartitionPolicy? policy,
        IReadOnlyList<DataAsset> assets, Dictionary<DataAsset, DatabaseObjectName> identities)
    {
        if (policy is null)
            return null;

        var partition = RelationalPartitionPlanning.Resolve(policy, assets, identities);
        identities[partition.Asset] = partition.Parent;
        return partition;
    }

    private static bool IsDdlFailure(ProvisioningDiagnostic diagnostic) => diagnostic.Code == "PROV009";

    private static bool IsPartitionDdlFailure(ProvisioningDiagnostic diagnostic)
        => diagnostic.Code is "PROV002" or "PROV003" or "PROV008" or "PROV009";

    private SchemaProvisioningPlan RenderPartitionPlan(Schema schema, List<ProvisioningDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        var commands = ScriptRenderer.Plan(schema).Select(command =>
            new ProvisioningSqlCommand(command.CommandText, command.Operation.ToString(), command.ObjectName, command.IsProceduralBlock)).ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        var script = string.Join(Environment.NewLine, commands.Select(command => command.CommandText.TrimEnd()));
        return new(script, diagnostics.ToArray()) { Commands = Array.AsReadOnly(commands) };
    }

    private SchemaProvisioningPlan RenderScript(Schema schema, List<ProvisioningDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        string script;
        try { script = ScriptRenderer.Render(schema); }
        catch (Exception error) when (error is NotSupportedException or ArgumentException)
        {
            diagnostics.Add(new("PROV009", "*", error.Message));
            return new(string.Empty, diagnostics);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(script, diagnostics.ToArray());
    }

    private Table[] ReferenceTables(IReadOnlyList<DataAsset> assets, DataContract metadata,
        IReadOnlyDictionary<DataAsset, DatabaseObjectName> identities, HashSet<string> selected,
        ContractProvisioningOptions options, ICollection<ProvisioningDiagnostic> diagnostics)
    {
        var tables = new List<Table>();
        foreach (var asset in assets)
        {
            if (!identities.TryGetValue(asset, out var identity) || !selected.Add(identity.Key)) continue;
            // A partition provider also verifies the target constraint in referenced table metadata.
            if (options.PartitionPolicy is not null)
            {
                var keysOnly = options with
                {
                    Constraints = ContractConstraintOptions.PrimaryKey | ContractConstraintOptions.Unique,
                    Descriptions = false
                };
                tables.Add(Map(asset, identity, metadata, identities, keysOnly, diagnostics).Build());
                continue;
            }

            // DubUrl validates key types at both endpoints; external tables are never rendered.
            tables.Add(new TableBuilder().WithIdentity(identity).WithColumns(columns =>
            {
                foreach (var field in asset.Schema!.Fields)
                    columns.Add(c => MapStorageColumn(c, asset, field, diagnostics));
                return columns;
            }).Build());
        }
        return tables.ToArray();
    }

    private void ReportCommentSupport(DataContract contract, ContractProvisioningOptions options,
        ICollection<ProvisioningDiagnostic> diagnostics)
    {
        if (options.Descriptions && !ScriptRenderer.SupportsComments
            && contract.Assets.Any(asset => !string.IsNullOrWhiteSpace(asset.Description)
                || asset.Schema?.Fields.Any(field => !string.IsNullOrWhiteSpace(field.Description)) == true))
        {
            diagnostics.Add(ScriptRenderer.EngineSupportsComments
                ? new("PROV006", "*", $"The current DubUrl renderer does not implement database comments for dialect '{Dialect.GetType().Name}'; descriptions were omitted.")
                : new("PROV012", "*", $"Dialect '{Dialect.GetType().Name}' cannot express database comments; descriptions were omitted."));
        }
    }

    private Dictionary<DataAsset, DatabaseObjectName> ResolveIdentities(DataContract contract,
        IReadOnlyList<DataAsset> assets, ICollection<ProvisioningDiagnostic> diagnostics,
        ContractProvisioningOptions options, CancellationToken cancellationToken)
    {
        var resolver = new RelationalObjectNameResolver(Dialect, contract, options.UseSourceQualifiers);
        var identities = new Dictionary<DataAsset, DatabaseObjectName>();
        foreach (var asset in assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ValidatePhysicalColumns(asset, diagnostics)) continue;
            identities.Add(asset, resolver.Resolve(asset, diagnostics));
        }
        return identities;
    }

    internal ITableBuilder Map(DataAsset asset, DatabaseObjectName tableName, DataContract contract,
        IReadOnlyDictionary<DataAsset, DatabaseObjectName> identities, ContractProvisioningOptions options,
        ICollection<ProvisioningDiagnostic> diagnostics, ResolvedPartitionPolicy? partition = null)
    {
        var schema = asset.Schema ?? throw new InvalidOperationException($"Asset '{asset.Id}' requires a schema.");
        var hasPrimaryKey = options.Constraints.HasFlag(ContractConstraintOptions.PrimaryKey)
            && schema.PrimaryKey.Count > 0;
        string[] primaryKeyColumns = [];
        string? primaryKeyError = null;
        var primaryKeyIsValid = !hasPrimaryKey
            || TryColumns(schema, schema.PrimaryKey, out primaryKeyColumns, out primaryKeyError);
        if (!primaryKeyIsValid)
            diagnostics.Add(new("PROV002", asset.Id, primaryKeyError!));

        var columnContext = new ColumnMappingContext(asset, options, hasPrimaryKey,
            primaryKeyIsValid, primaryKeyColumns, partition?.Fields, diagnostics);
        var constraintContext = new TableConstraintMappingContext(asset, contract, identities, options,
            hasPrimaryKey, primaryKeyIsValid, primaryKeyColumns);
        var table = new TableBuilder().WithIdentity(tableName)
            .WithColumns(columns => AddColumns(columns, columnContext))
            .WithConstraints(constraints => AddTableConstraints(constraints, constraintContext, diagnostics));
        if (partition is not null)
            table.WithPartitioning(partition.Layout);
        return options.Descriptions && ScriptRenderer.SupportsComments
            ? table.WithDescription(asset.Description)
            : table;
    }

    private ColumnCollectionBuilder AddColumns(ColumnCollectionBuilder columns, ColumnMappingContext context)
    {
        foreach (var field in context.Asset.Schema!.Fields)
            columns.Add(column => MapColumn(column, field, context));
        return columns;
    }

    private IColumnBuilder MapColumn(ColumnBuilder column, DataField field, ColumnMappingContext context)
    {
        var partitionType = context.PartitionFields?.Contains(field.Name) == true
            ? RelationalPartitionPlanning.QualifiedKeyType(field) : null;
        var constraints = partitionType is { } builtIn
            ? column.WithName(field.PhysicalName ?? field.Name).WithType(builtIn)
            : MapStorageColumn(column, context.Asset, field, context.Diagnostics);
        ApplyColumnConstraints(constraints, field, context.Options, context.HasPrimaryKey,
            context.PrimaryKeyIsValid, context.PrimaryKeyColumns);
        if (context.Options.Descriptions && ScriptRenderer.SupportsComments)
            constraints.WithDescription(field.Description);
        if (context.Options.Constraints.HasFlag(ContractConstraintOptions.Checks))
            AddChecks(column, constraints, context.Asset, field, context.Diagnostics);
        ApplyDefault(constraints, field, context);
        return column;
    }

    private void ApplyDefault(IColumnConstraintBuilder builder, DataField field, ColumnMappingContext context)
    {
        if (field is { DefaultValue: null, DefaultExpression: null }) return;
        try
        {
            var column = builder.Build();
            if (RelationalColumnDefaults.RequiresTextLength(field.DefaultExpression?.Kind)
                && IsString(column.Type) && column is not VarLengthColumn { Length: > 0 })
                throw new ArgumentException("Declare an explicit positive SQL text length using a physical length or maxLength.");
            var storage = ResolveDefaultStorage(column);
            if (field.DefaultValue is { } literal)
            {
                if (field.DefaultExpression is not null)
                    throw new ArgumentException("Declare only one defaultValue or defaultExpression.");
                RelationalColumnDefaults.ApplyLiteral(Dialect, builder, literal, storage);
            }
            else if (field.DefaultExpression is { } expression)
            {
                RelationalColumnDefaults.ApplyExpression(builder, expression, storage);
            }
        }
        catch (Exception error) when (error is NotSupportedException or ArgumentException or KeyNotFoundException)
        {
            context.Diagnostics.Add(new("PROV009", context.Asset.Id,
                $"Invalid default on field '{field.Name}' for dialect '{Dialect.GetType().Name}'. {error.Message}"));
        }
    }

    private PhysicalTypeDefinition? ResolveDefaultStorage(Column column)
    {
        var length = column is VarLengthColumn sized ? sized.Length : (int?)null;
        var precision = column is NumericColumn numeric ? numeric.Precision : 0;
        var scale = column is NumericColumn scaled ? scaled.Scale : 0;
        var resolved = string.Empty;
        var native = column.NativeType is not null
            && NativeTypeRegistry.Default.TryResolve(Dialect, column.NativeType, out resolved);
        var type = native
            ? resolved
            : Dialect.DbTypeMapper.ToDictionary()[column.Type.ToString()].ToString()!;
        var sqlType = Dialect.SchemaSqlRenderer.RenderColumnType(Dialect, type, length, precision, scale, native);
        PhysicalTypeDefinition.TryParse(sqlType, out var storage);
        return storage;
    }

    private IColumnConstraintBuilder MapStorageColumn(ColumnBuilder column, DataAsset asset, DataField field,
        ICollection<ProvisioningDiagnostic> diagnostics)
    {
        var logicalType = DbTypeMapper.Resolve(field, TypeMappingOptions.LegacyCompatibility).DatabaseType!.Value;
        if (IsString(logicalType) && RelationalColumnDefaults.RequiresTextLength(field.DefaultExpression?.Kind))
            logicalType = ResolveBoundedTextType(field, logicalType);
        var builder = column.WithName(field.PhysicalName ?? field.Name).WithType(logicalType);
        ApplyStringDimensions(builder, field, logicalType);
        return ApplyPhysicalType(builder, asset, field, diagnostics);
    }

    private System.Data.DbType ResolveBoundedTextType(DataField field, System.Data.DbType logicalType)
    {
        if (PhysicalTypeDefinition.TryParse(field.PhysicalType, out var physical)
            && RelationalColumnDefaults.IsFixedText(physical!.NativeType.Name))
            return System.Data.DbType.StringFixedLength;
        // PostgreSQL's TEXT has no length modifier. VARCHAR uses the same database encoding.
        return Dialect is DubUrl.Provider.PostgreSql.Sql.PgsqlDialect or DubUrl.Provider.PostgreSql.Sql.CockRoachDialect
            ? System.Data.DbType.AnsiString : logicalType;
    }

    private void ApplyStringDimensions(IColumnTypeSettingsBuilder builder, DataField field, System.Data.DbType type)
    {
        if (!NeedsStringDimensions(field, type)) return;
        if (DeclaredMaximumLength(field) is int length) builder.WithLength(length);
        else if (!RelationalColumnDefaults.RequiresTextLength(field.DefaultExpression?.Kind) && UsesUnboundedText(field, type))
            builder.WithLength(VarLengthColumn.Unbounded);
    }

    private bool NeedsStringDimensions(DataField field, System.Data.DbType type)
    {
        if (!IsString(type) || (!UsesStringDimensions() && !RelationalColumnDefaults.RequiresTextLength(field.DefaultExpression?.Kind)))
            return false;
        return !PhysicalTypeDefinition.TryParse(field.PhysicalType, out var physical)
            || physical is { Length: null, Precision: null };
    }

    private static int? DeclaredMaximumLength(DataField field)
    {
        var maximum = field.Constraints.FirstOrDefault(c => c.Kind.Equals("maxLength", StringComparison.OrdinalIgnoreCase))?.Value;
        return long.TryParse(Convert.ToString(maximum, System.Globalization.CultureInfo.InvariantCulture), out var length)
            && length is > 0 and <= int.MaxValue ? (int)length : null;
    }

    private bool UsesUnboundedText(DataField field, System.Data.DbType type)
        => Dialect is DubUrl.Provider.SqlServer.Sql.TSqlDialect && field.PhysicalType is null
            && type is System.Data.DbType.String or System.Data.DbType.AnsiString;

    private static bool IsString(System.Data.DbType type) => type is System.Data.DbType.String or System.Data.DbType.AnsiString
        or System.Data.DbType.StringFixedLength or System.Data.DbType.AnsiStringFixedLength;

    private bool UsesStringDimensions() => Dialect is DubUrl.Provider.SqlServer.Sql.TSqlDialect
        or DubUrl.Provider.MySql.Sql.MySqlDialect or DubUrl.Provider.MySql.Sql.SingleStoreDialect
        or DubUrl.Provider.Teradata.Sql.TeradataDialect;

    private IColumnConstraintBuilder ApplyPhysicalType(IColumnTypeSettingsBuilder typeBuilder, DataAsset asset,
        DataField field, ICollection<ProvisioningDiagnostic> diagnostics)
    {
        if (field.PhysicalType is null) return typeBuilder;
        var hasDefault = field.DefaultValue is not null || field.DefaultExpression is not null;
        if (!PhysicalTypeDefinition.TryParse(field.PhysicalType, out var physicalType))
        {
            diagnostics.Add(hasDefault
                ? new("PROV009", asset.Id, $"Invalid physical type '{field.PhysicalType}' on defaulted field '{field.Name}'.")
                : new("PROV005", asset.Id,
                    $"Physical type '{field.PhysicalType}' on field '{field.Name}' is unsupported; logical type mapping was used."));
            return typeBuilder;
        }
        if (hasDefault && physicalType is { Precision: int precision, Scale: int scale } && scale >= precision)
        {
            diagnostics.Add(new("PROV009", asset.Id,
                $"Defaulted field '{field.Name}' requires a scale less than precision with this DubUrl version."));
            return typeBuilder;
        }
        var constraints = field.DefaultExpression?.Kind == DefaultKind.NextSequenceValue
            && physicalType is { Length: > 0, NativeType.Name: "decimal" or "numeric" or "number" or "dec" }
                ? typeBuilder.WithPrecision(physicalType.Length.Value).WithScale(0)
                : ApplyPhysicalDimensions(typeBuilder, physicalType!);
        if (!NativeTypeRegistry.Default.TryResolve(Dialect, physicalType!.NativeType, out _))
        {
            diagnostics.Add(new("PROV005", asset.Id,
                $"Physical type '{field.PhysicalType}' on field '{field.Name}' is not supported by target dialect '{Dialect.GetType().Name}'; logical type mapping was used."));
        }

        constraints.WithNativeType(physicalType.NativeType, NativeTypeFallback.LogicalType);
        return constraints;
    }

    private static IColumnConstraintBuilder ApplyPhysicalDimensions(IColumnTypeSettingsBuilder builder,
        PhysicalTypeDefinition physicalType) => physicalType switch
        {
            { Precision: int precision, Scale: int scale } => builder.WithPrecision(precision).WithScale(scale),
            { Length: int length } => builder.WithLength(length),
            _ => builder
        };

    private static void ApplyColumnConstraints(IColumnConstraintBuilder builder, DataField field,
        ContractProvisioningOptions options, bool hasPrimaryKey, bool primaryKeyIsValid,
        IReadOnlyCollection<string> primaryKeyColumns)
    {
        if (ConstraintBoolean(field, "unique") && options.Constraints.HasFlag(ContractConstraintOptions.Unique)) builder.WithUnique();
        var isPrimaryKey = primaryKeyIsValid && hasPrimaryKey
            && primaryKeyColumns.Contains(field.PhysicalName ?? field.Name, StringComparer.Ordinal);
        if (isPrimaryKey
            || (!field.Nullable && options.Constraints.HasFlag(ContractConstraintOptions.Required)))
            builder.WithNotNullable();
        else
            builder.WithNullable();
    }

    private void AddChecks(ColumnBuilder column, IColumnConstraintBuilder builder, DataAsset asset,
        DataField field, ICollection<ProvisioningDiagnostic> diagnostics)
    {
        foreach (var constraint in field.Constraints.Where(value => value.Kind != "unique" && !IsTablePrimaryKey(value, asset, field)))
        {
            if (IsStorageLengthBound(column, constraint)) continue;
            var check = MapCheck(column, constraint, asset, field, diagnostics);
            if (check is not null)
            {
                builder.WithCheck(_ => check);
            }
            else if (!IsSpecialCheck(constraint))
            {
                diagnostics.Add(new("PROV004", asset.Id,
                    $"Constraint '{constraint.Kind}' on field '{field.Name}' is not supported."));
            }
        }
    }

    private bool IsStorageLengthBound(ColumnBuilder builder, DataConstraint constraint)
    {
        if (!TryMaximumLength(constraint, out var maximum)) return false;
        var column = ((IColumnBuilder)builder).Build();
        if (!IsString(column.Type)) return false;

        StringLengthEnforcement storage;
        try { storage = ScriptRenderer.GetStringLengthEnforcement(column); }
        catch (Exception error) when (error is NotSupportedException or ArgumentException)
        {
            // The final renderer reports PROV009 without partial SQL.
            return false;
        }

        return Dialect switch
        {
            // LEN cannot exceed the number of bytes in VARCHAR or code units in NVARCHAR.
            DubUrl.Provider.SqlServer.Sql.TSqlDialect => storage.GuaranteesMaximum(maximum, StringLengthUnit.Bytes)
                || storage.GuaranteesMaximum(maximum, StringLengthUnit.Utf16CodeUnits),
            DubUrl.Provider.PostgreSql.Sql.PgsqlDialect => storage.GuaranteesMaximum(maximum, StringLengthUnit.Characters),
            DubUrl.Provider.MySql.Sql.MySqlDialect => storage.GuaranteesMaximum(maximum, StringLengthUnit.Bytes),
            _ => false
        };
    }

    private static bool TryMaximumLength(DataConstraint constraint, out long maximum)
    {
        maximum = 0;
        return constraint.Kind.Equals("maxLength", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(Convert.ToString(constraint.Value, System.Globalization.CultureInfo.InvariantCulture), out maximum)
            && maximum >= 0;
    }

    private static bool IsTablePrimaryKey(DataConstraint constraint, DataAsset asset, DataField field)
        => constraint.Kind.Equals("primaryKey", StringComparison.OrdinalIgnoreCase) && constraint.Value is true
            && asset.Schema!.PrimaryKey.Any(name => name == field.Name || name == field.PhysicalName);

    private static bool IsSpecialCheck(DataConstraint constraint) =>
        constraint.Kind.Equals("pattern", StringComparison.OrdinalIgnoreCase)
        || constraint.Kind.Equals("enum", StringComparison.OrdinalIgnoreCase);

    private static TableConstraintCollectionBuilder AddTableConstraints(TableConstraintCollectionBuilder constraints,
        TableConstraintMappingContext context, ICollection<ProvisioningDiagnostic> diagnostics)
    {
        if (context.HasPrimaryKey && context.PrimaryKeyIsValid)
            constraints.AddPrimaryKey(primaryKey => primaryKey.WithColumnNames(context.PrimaryKeyColumns));
        if (context.Options.PartitionPolicy is not null && context.Options.Constraints.HasFlag(ContractConstraintOptions.Unique))
        {
            foreach (var key in context.Asset.Schema!.UniqueKeys)
            {
                if (TryColumns(context.Asset.Schema, key, out var columns, out var error))
                    constraints.AddUnique(unique => unique.WithColumnNames(columns));
                else
                    diagnostics.Add(new("PROV002", context.Asset.Id, error!));
            }
        }
        if (context.Options.Constraints.HasFlag(ContractConstraintOptions.ForeignKeys))
            AddForeignKeys(constraints, context, diagnostics);
        return constraints;
    }

    private static void AddForeignKeys(TableConstraintCollectionBuilder constraints,
        TableConstraintMappingContext context,
        ICollection<ProvisioningDiagnostic> diagnostics)
    {
        for (var index = 0; index < context.Asset.Schema!.Relationships.Count; index++)
        {
            var relationship = context.Asset.Schema.Relationships[index];
            if (relationship.Kind != "foreignKey") continue;
            if (!TryResolveForeignKey(context, relationship, out var target,
                out var targetIdentity, out var sourceColumns, out var targetColumns, out var error))
            {
                diagnostics.Add(new("PROV003", context.Asset.Id, error));
                continue;
            }
            var targetName = target!.Id.Contains("#/schema/", StringComparison.Ordinal) ? target.Name : target.Id;
            var name = relationship.Name ?? $"FK_{context.Asset.Id}_{targetName}_{index + 1}";
            constraints.AddForeignKey(foreignKey => foreignKey.WithName(name)
                .FromColumns(sourceColumns).References(targetIdentity!, targetColumns));
        }
    }

    private static bool TryResolveForeignKey(TableConstraintMappingContext context, DataRelationship relationship,
        out DataAsset? target, out DatabaseObjectName? targetIdentity, out string[] sourceColumns,
        out string[] targetColumns, out string error)
    {
        target = context.Contract.Assets.FirstOrDefault(value => value.Id == relationship.TargetAsset
            || value.Name == relationship.TargetAsset);
        targetIdentity = null;
        sourceColumns = [];
        targetColumns = [];
        if (target?.Schema is null || !context.Identities.TryGetValue(target, out targetIdentity))
        {
            error = $"Relationship to '{relationship.TargetAsset}' does not resolve to a provisioned table.";
            return false;
        }
        if (!TryColumns(context.Asset.Schema!, relationship.Fields, out sourceColumns, out var sourceError))
        {
            error = sourceError!;
            return false;
        }
        if (!TryColumns(target.Schema, relationship.TargetFields, out targetColumns, out var targetError))
        {
            error = targetError!;
            return false;
        }
        error = string.Empty;
        return true;
    }

    private static bool ConstraintBoolean(DataField field, string kind) =>
        field.Constraints.FirstOrDefault(x => x.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase))?.Value is true;

    private ICheckBuildable? MapCheck(IColumnName column, DataConstraint constraint, DataAsset asset,
        DataField field, ICollection<ProvisioningDiagnostic> diagnostics)
    {
        if (constraint.Kind.Equals("pattern", StringComparison.OrdinalIgnoreCase))
            return MapPatternCheck(column, constraint, asset, field, diagnostics);
        if (constraint.Kind.Equals("enum", StringComparison.OrdinalIgnoreCase))
            return MapMembershipCheck(column, constraint, asset, field, diagnostics);
        return MapComparisonCheck(column, constraint);
    }

    private ICheckBuildable? MapPatternCheck(IColumnName column, DataConstraint constraint, DataAsset asset,
        DataField field, ICollection<ProvisioningDiagnostic> diagnostics)
    {
        if (constraint.Value is string pattern
            && (Dialect.Capabilities ?? DialectCapabilities.Default).SupportsRegularExpressionChecks)
        {
            return ((ICheckBuilder)new CheckBuilder(column)).WithRegex(
                expression => expression.WithCurrentColumn(), pattern,
                field.Required ? RegexNullBehavior.RejectNull : RegexNullBehavior.AllowNull);
        }

        diagnostics.Add(new("PROV004", asset.Id,
            $"Constraint 'pattern' on field '{field.Name}' is not supported by target dialect '{Dialect.GetType().Name}'."));
        return null;
    }

    private static ICheckBuildable? MapMembershipCheck(IColumnName column, DataConstraint constraint,
        DataAsset asset, DataField field, ICollection<ProvisioningDiagnostic> diagnostics)
    {
        if (!TryMembershipValues(constraint.Value, out var values, out var error))
        {
            diagnostics.Add(new("PROV004", asset.Id,
                $"Constraint 'enum' on field '{field.Name}' {error}."));
            return null;
        }
        var nullBehavior = values.Any(value => value is null)
            ? NullMembershipBehavior.MatchNull
            : NullMembershipBehavior.SqlThreeValuedLogic;
        return ((ICheckBuilder)new CheckBuilder(column)).WithMembership(
            expression => expression.WithCurrentColumn(), values, nullBehavior);
    }

    private static ICheckBuildable? MapComparisonCheck(IColumnName column, DataConstraint constraint)
    {
        var (op, length) = constraint.Kind.ToLowerInvariant() switch
        {
            "minimum" => (">=", false), "maximum" => ("<=", false),
            "exclusiveminimum" => (">", false), "exclusivemaximum" => ("<", false),
            "minlength" => (">=", true), "maxlength" => ("<=", true),
            _ => (null, false)
        };
        if (op is null || constraint.Value is null) return null;
        return ((ICheckBuilder)new CheckBuilder(column)).WithComparison(
            left => length ? left.WithFunctionCurrentColumn("Length") : left.WithCurrentColumn(),
            op, right => right.WithValue(constraint.Value));
    }

    private static bool TryMembershipValues(object? value, out object?[] values, out string error)
    {
        values = [];
        if (value is not System.Collections.IEnumerable sequence || value is string)
        {
            error = "does not contain a value collection";
            return false;
        }
        values = sequence.Cast<object?>().ToArray();
        if (values.Length == 0)
        {
            error = "has no values";
            return false;
        }
        var types = values.Where(item => item is not null).Select(item => item!.GetType()).Distinct().ToArray();
        if (types.Length > 1)
        {
            error = "contains incompatible value types";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private static bool TryColumns(DataSchema schema, IReadOnlyList<string> names,
        out string[] columns, out string? error)
    {
        var resolved = new List<string>();
        foreach (var name in names)
        {
            var matches = schema.Fields.Where(field => field.Name == name).ToArray();
            if (matches.Length == 0)
                matches = schema.Fields.Where(field => field.PhysicalName == name).ToArray();
            if (matches.Length != 1)
            {
                columns = [];
                error = matches.Length == 0
                    ? $"Field reference '{name}' does not resolve to a column."
                    : $"Field reference '{name}' is ambiguous.";
                return false;
            }
            resolved.Add(matches[0].PhysicalName ?? matches[0].Name);
        }
        if (resolved.Count == 0 || resolved.Distinct(StringComparer.Ordinal).Count() != resolved.Count)
        {
            columns = [];
            error = resolved.Count == 0
                ? "At least one field reference is required."
                : "Field references resolve to duplicate physical columns.";
            return false;
        }
        columns = resolved.ToArray();
        error = null;
        return true;
    }

    private static bool ValidatePhysicalColumns(DataAsset asset,
        ICollection<ProvisioningDiagnostic> diagnostics)
    {
        if (asset.Schema is null)
            throw new InvalidOperationException($"Asset '{asset.Id}' requires a schema.");
        var duplicates = asset.Schema.Fields.GroupBy(field => field.PhysicalName ?? field.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        if (duplicates.Length == 0) return true;
        diagnostics.Add(new("PROV008", asset.Id,
            $"Duplicate physical column name(s) {string.Join(", ", duplicates)}; the table was not provisioned."));
        return false;
    }
}
