namespace Packata.Core.Contracts;

/// <summary>
/// Standards-neutral representation of a contract describing one or more data assets.
/// </summary>
public sealed record DataContract(
    ContractIdentity Identity,
    ContractMetadata Metadata,
    IReadOnlyList<DataAsset> Assets,
    IReadOnlyList<DataEndpoint> Endpoints,
    ContractGovernance Governance,
    ExtensionMetadata? Extensions = null,
    Sla? Sla = null,
    Lifecycle? Lifecycle = null)
{
    public ExtensionMetadata Extensions { get; init; } = Extensions ?? ExtensionMetadata.Empty;
}

public sealed record ContractIdentity(
    string Id,
    string? Name = null,
    string? Version = null,
    string? Status = null);

public sealed record ContractMetadata(
    string? Title = null,
    string? Description = null,
    string? Domain = null,
    IReadOnlyList<string>? Tags = null)
{
    public IReadOnlyList<string> Tags { get; init; } = Tags ?? [];
}

public sealed record DataAsset(
    string Id,
    string Name,
    string? PhysicalName,
    string? Description,
    AssetKind Kind,
    DataSchema? Schema,
    IReadOnlyList<EndpointBinding>? EndpointBindings = null,
    IReadOnlyList<DataQualityRule>? QualityRules = null,
    ExtensionMetadata? Extensions = null,
    CategoryTableDefinition? CategoryTable = null)
{
    public IReadOnlyList<FieldLineage> Lineage { get; init; } = [];
    public string? StableId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SemanticMetadata? Semantics { get; init; }
    public IReadOnlyList<EndpointBinding> EndpointBindings { get; init; } = EndpointBindings ?? [];
    public IReadOnlyList<DataQualityRule> QualityRules { get; init; } = QualityRules ?? [];
    public ExtensionMetadata Extensions { get; init; } = Extensions ?? ExtensionMetadata.Empty;
}

public enum AssetKind
{
    Unknown,
    Table,
    View,
    Topic,
    File,
    Object
}

public sealed record DataSchema(
    IReadOnlyList<DataField> Fields,
    IReadOnlyList<string>? PrimaryKey = null,
    IReadOnlyList<DataRelationship>? Relationships = null,
    ExtensionMetadata? Extensions = null,
    bool AllowAdditionalProperties = true,
    bool EnforcePropertyOrder = false)
{
    public IReadOnlyList<DataMeasure> Measures { get; init; } = [];
    public IReadOnlyList<IReadOnlyList<string>> UniqueKeys { get; init; } = [];
    public IReadOnlyList<DataIndex> Indexes { get; init; } = [];
    public SpatialExtent? SpatialExtent { get; init; }
    public IReadOnlyList<string> PrimaryKey { get; init; } = PrimaryKey ?? [];
    /// <summary>Identifies the fields whose values are guaranteed within each partition.</summary>
    /// <value>Canonical field names in partition key order.</value>
    public IReadOnlyList<string> PartitionKeys { get; init; } = [];
    public IReadOnlyList<DataRelationship> Relationships { get; init; } = Relationships ?? [];
    public ExtensionMetadata Extensions { get; init; } = Extensions ?? ExtensionMetadata.Empty;
}

public sealed record DataField(
    string Name,
    string? LogicalType,
    string? PhysicalType = null,
    string? Format = null,
    bool Required = false,
    IReadOnlyList<DataConstraint>? Constraints = null,
    IReadOnlyList<DataQualityRule>? QualityRules = null,
    IReadOnlyList<DataField>? Children = null,
    ExtensionMetadata? Extensions = null,
    string? PhysicalName = null,
    string? Description = null,
    bool Nullable = false,
    DataField? Items = null,
    ValueDomain? ValueDomain = null,
    string? Language = null,
    DataMap? Map = null)
{
    /// <summary>Whether the source established nullability for the row field.</summary>
    /// <value>False when the source leaves nullability unspecified.</value>
    public bool IsNullabilityKnown { get; init; } = true;

    public SpatialDescriptor? Spatial { get; init; }
    public PartitionKeyDeclaration? PartitionKey { get; init; }
    /// <summary>Optional unit of the field's values, independent of their type or representation.</summary>
    /// <value>The original case-sensitive unit token, when declared.</value>
    public string? Unit { get; init; }
    public MeasurementDescriptor? Measurement { get; init; }
    public string? StableId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SemanticMetadata? Semantics { get; init; }
    public PhysicalTypeContext? PhysicalTypeContext { get; init; }
    public ColumnDefaultLiteral? DefaultValue { get; init; }
    public ColumnDefaultExpression? DefaultExpression { get; init; }

    private readonly IReadOnlyList<DataConstraint> _constraints = Array.AsReadOnly((Constraints ?? []).ToArray());
    public IReadOnlyList<DataConstraint> Constraints
    {
        get => ValueDomain?.ProjectConstraints(_constraints) ?? _constraints;
        init => _constraints = Array.AsReadOnly(value.ToArray());
    }
    public IReadOnlyList<DataQualityRule> QualityRules { get; init; } = QualityRules ?? [];
    public IReadOnlyList<DataField> Children { get; init; } = Children ?? [];
    public ExtensionMetadata Extensions { get; init; } = Extensions ?? ExtensionMetadata.Empty;
}

/// <summary>A source field's partition-key declaration. Position is the source's one-based ordinal when supplied.</summary>
/// <remarks>The declaration records intent only. A deployment policy supplies the physical layout.</remarks>
public sealed record PartitionKeyDeclaration(bool? IsPartitionKey, int? Position, string? SourcePath = null);

/// <summary>An explicit canonical map key/value shape, independent of target libraries.</summary>
public sealed record DataMap(DataField Key, DataField Value);

public sealed record DataConstraint(string Kind, object? Value);

public sealed record DataRelationship(
    IReadOnlyList<string> Fields,
    string TargetAsset,
    IReadOnlyList<string> TargetFields,
    string? Name = null,
    string Kind = "foreignKey",
    ExtensionMetadata? Extensions = null)
{
    public ExtensionMetadata Extensions { get; init; } = Extensions ?? ExtensionMetadata.Empty;
}

public sealed record EndpointBinding(string EndpointId, string? AssetPath = null)
{
    /// <summary>Describes how directories encode partition values for this binding.</summary>
    /// <value>The layout, or null when unspecified.</value>
    public PartitionLayout? PartitionLayout { get; init; }
}

public enum PartitionLayout
{
    /// <summary>Directory segments identify their keys by name, independently of key order.</summary>
    Hive,

    /// <summary>Directory levels follow the schema's partition key order.</summary>
    Positional
}

public sealed record DataEndpoint(
    string Id,
    string? Name,
    EndpointKind Kind,
    string? Environment,
    DataLocation Location,
    DataFormat? Format = null,
    ExtensionMetadata? Extensions = null)
{
    public ExtensionMetadata Extensions { get; init; } = Extensions ?? ExtensionMetadata.Empty;
}

public enum EndpointKind
{
    Unknown,
    File,
    Database,
    ObjectStorage,
    Stream,
    Api,
    Inline
}

public abstract record DataLocation;

public sealed record PathLocation(IReadOnlyList<string> Paths) : DataLocation
{
    /// <summary>Whether the declared paths can be interpreted as local file glob patterns.</summary>
    /// <value>True for declared paths, false for literal paths derived from a binding.</value>
    public bool AllowsGlobPatterns { get; init; } = true;
}

public sealed record ConnectionLocation(
    string Scheme,
    string? Host = null,
    int? Port = null,
    string? Database = null,
    string? Namespace = null,
    string? ConnectionUrl = null,
    string? Catalog = null) : DataLocation;

public sealed record InlineLocation(object? Value) : DataLocation
{
    private readonly object? _value = Value;
    private readonly Lazy<object?>? _mappedValue;

    public object? Value
    {
        get => _mappedValue is { } mapped ? mapped.Value : _value;
        init
        {
            _value = value;
            _mappedValue = null;
            JsonPayload = null;
        }
    }

    internal DeferredInlineJson? JsonPayload { get; private init; }
    internal DeferredInlineJson? UnmaterializedJson => _mappedValue is { IsValueCreated: false } ? JsonPayload : null;

    internal InlineLocation(DeferredInlineJson payload, Func<object?, object?> map)
        : this((object?)null)
    {
        JsonPayload = payload;
        _mappedValue = new(() => map(payload.Materialize()));
    }

    protected override bool PrintMembers(System.Text.StringBuilder builder)
    {
        if (base.PrintMembers(builder)) builder.Append(", ");
        if (JsonPayload is null) builder.Append("Value = ").Append(_value);
        else builder.Append("Inline JSON");
        return builder.Length > 0;
    }
}

public sealed record DataFormat(
    string? Name,
    string? MediaType = null,
    string? Encoding = null,
    string? Compression = null,
    IReadOnlyDictionary<string, object?>? Options = null)
{
    public IReadOnlyDictionary<string, object?> Options { get; init; } =
        Options ?? new Dictionary<string, object?>();
}

public sealed record ContractGovernance(
    Ownership? Ownership = null,
    TermsOfUse? Terms = null,
    IReadOnlyList<ServiceLevel>? ServiceLevels = null,
    IReadOnlyList<AuthoritativeReference>? References = null,
    ExtensionMetadata? Extensions = null)
{
    public IReadOnlyList<ServiceLevel> ServiceLevels { get; init; } = ServiceLevels ?? [];
    public IReadOnlyList<AuthoritativeReference> References { get; init; } = References ?? [];
    public ExtensionMetadata Extensions { get; init; } = Extensions ?? ExtensionMetadata.Empty;
}

public sealed record Ownership(
    string? Owner,
    IReadOnlyList<string>? Roles = null)
{
    public IReadOnlyList<string> Roles { get; init; } = Roles ?? [];
}

public sealed record TermsOfUse(
    string? Usage = null,
    string? Limitations = null,
    string? Billing = null);

public sealed record ServiceLevel(
    string Name,
    string? Description = null,
    object? Value = null);

public sealed record AuthoritativeReference(
    string Url,
    string? Type = null,
    string? Description = null);
