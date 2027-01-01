using Packata.Core.Contracts;
using Packata.OpenDataContract.ServerTypes;
using Packata.OpenDataContract.Types;
using CoreContract = Packata.Core.Contracts.DataContract;

namespace Packata.OpenDataContract.Mapping;

public sealed class OpenDataContractMapper : IDataContractMapper<DataContract>
{
    private readonly OdcsBindings bindings;
    private readonly OdcsMappingOptions options;

    public OpenDataContractMapper()
    {
        bindings = OdcsBindings.Default;
        options = OdcsMappingOptions.Default;
    }

    public OpenDataContractMapper(OdcsMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Schema);
        ArgumentNullException.ThrowIfNull(options.Field);
        ArgumentNullException.ThrowIfNull(options.Server);
        bindings = new(options);
        this.options = options;
    }

    public MappingResult<CoreContract> Map(DataContract document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var diagnostics = new List<MappingDiagnostic>();
        PropertyRequirementsMapper.CheckPlacements(document, diagnostics, bindings);
        var servers = options.ExcludeApiServers
            ? document.Servers.Where(server => server is not ApiServer).ToList() : document.Servers;
        var directory = DirectoryServer(servers);
        var endpoints = MapEndpoints(document, servers, directory, diagnostics);
        var canBindEndpoints = servers.Count <= 1;
        if (!canBindEndpoints && document.Schema.Count > 0)
        {
            diagnostics.Add(new MappingDiagnostic(
                "ODCS001",
                MappingSeverity.Warning,
                "servers",
                "Multiple servers cannot be unambiguously assigned to schema objects; endpoints were retained without inferred bindings."));
        }

        var assets = document.Schema
            .Select(schema => MapAsset(schema, AssetEndpoints(schema, endpoints, directory, canBindEndpoints), diagnostics) with { StableId = schema.Id, Lineage = LineageMapper.Map(schema, document.Schema, diagnostics) })
            .ToArray();
        assets = CategoryTableMapper.Map(document, assets, diagnostics, bindings);

        var extensions = MapCustomProperties(document.Description?.CustomProperties, document.TagEntries);
        extensions = MapTeamTags(document.Team, extensions);
        var commitments = ServiceCommitmentMapper.Map(document, assets, diagnostics, options);
        if (commitments.Unmapped.Count > 0)
        {
            var values = extensions.TryGetNamespace("odcs", out var existing)
                ? new Dictionary<string, object?>(existing)
                : new Dictionary<string, object?>();
            values["slaProperties"] = commitments.Unmapped;
            extensions = ExtensionMetadata.For("odcs", values);
        }

        var contract = new CoreContract(
            new ContractIdentity(document.Id, document.Name, document.Version, document.Status),
            new ContractMetadata(
                Description: document.Description?.Purpose,
                Domain: document.Domain,
                Tags: document.Tags),
            assets,
            endpoints,
            new ContractGovernance(
                Terms: new TermsOfUse(
                    document.Description?.Usage,
                    document.Description?.Limitations),
                References: document.AuthoritativeDefinitions
                    .Where(x => !string.IsNullOrWhiteSpace(x.Url))
                    .Select(x => new AuthoritativeReference(x.Url!, x.Type))
                    .ToArray()),
            extensions,
            commitments.Sla,
            commitments.Lifecycle);

        return new MappingResult<CoreContract>(contract, diagnostics);
    }

    private static LocalFilesServer? DirectoryServer(IReadOnlyList<BaseServer> servers)
    {
        if (servers is not [LocalFilesServer local]) return null;
        return local.Path.EndsWith('/') || local.Path.EndsWith('\\') ? local : null;
    }

    private DataEndpoint[] MapEndpoints(DataContract document, IReadOnlyList<BaseServer> servers,
        LocalFilesServer? directory, ICollection<MappingDiagnostic> diagnostics)
    {
        if (directory is null) return servers.Select(MapEndpoint).ToArray();
        foreach (var schema in document.Schema.Where(schema => string.IsNullOrWhiteSpace(schema.PhysicalName)
            && !schema.Properties.Any(property => property.SemanticType != "measure"
                && FieldLineage.IsComputedLogic(property.TransformLogic))))
        {
            diagnostics.Add(new("ODCS006", MappingSeverity.Error, $"schema/{schema.Name}/physicalName",
                "A local directory server requires an explicit physicalName for each schema object."));
        }

        return document.Schema.Where(schema => !string.IsNullOrWhiteSpace(schema.PhysicalName)).Select(schema =>
            MapEndpoint(directory) with { Id = $"{directory.Server}/{schema.Name}",
                Location = new PathLocation([Path.Combine(directory.Path, schema.PhysicalName!)])
                { AllowsGlobPatterns = false } }).ToArray();
    }

    private static IReadOnlyList<DataEndpoint> AssetEndpoints(SchemaObject schema, DataEndpoint[] endpoints,
        LocalFilesServer? directory, bool canBind)
    {
        if (directory is not null)
            return endpoints.Where(endpoint => endpoint.Id == $"{directory.Server}/{schema.Name}").ToArray();
        return canBind ? endpoints : [];
    }

    private DataAsset MapAsset(SchemaObject schema, IReadOnlyList<DataEndpoint> endpoints,
        ICollection<MappingDiagnostic> diagnostics)
    {
        ReportProperties(schema.CustomProperties, $"schema/{schema.Name}", diagnostics);
        var (allowAdditional, enforceOrder) = PropertyRequirementsMapper.Map(schema, diagnostics, bindings);
        var sourceContext = SpatialDeclarations.SourceContext(endpoints);
        var rowProperties = schema.Properties.Where(property => property.SemanticType != "measure").ToArray();
        var fields = rowProperties.Select(property => MapField(property, $"schema/{schema.Name}/properties/{property.Name}", diagnostics, schema.Name, [property.Name], sourceContext)).ToArray();
        var measures = schema.Properties.Where(property => property.SemanticType == "measure")
            .Select(property => MeasureMapper.FromProperty(property, GetLogicalTypeName(property.LogicalType),
                MapUnit(property, $"schema/{schema.Name}/properties/{property.Name}", diagnostics)) with
            {
                Measurement = MapMeasurement(property, $"schema/{schema.Name}/properties/{property.Name}", diagnostics)
            }).ToArray();
        var primaryKey = rowProperties
            .Where(x => x.PrimaryKey)
            .OrderBy(x => x.PrimaryKeyPosition ?? int.MaxValue)
            .Select(x => x.Name)
            .ToArray();
        var (partitionKeys, partitionLayout) = PartitionDeclarationMapper.Map(schema, rowProperties, endpoints.Count, diagnostics);

        var relationships = schema.Relationships
            .Select(value => MapRelationship(value, schema.Name, null, diagnostics))
            .Concat(rowProperties.SelectMany(property => property.Relationships
                .Select(value => MapRelationship(value, schema.Name, property.Name, diagnostics))))
            .Where(value => value is not null).Cast<DataRelationship>().ToArray();

        return new DataAsset(
            schema.Name,
            schema.Name,
            schema.PhysicalName,
            schema.Description,
            MapAssetKind(schema.PhysicalType),
            new DataSchema(fields, primaryKey, relationships, AllowAdditionalProperties: allowAdditional, EnforcePropertyOrder: enforceOrder)
            {
                Indexes = IndexDeclarationMapper.Map(schema, diagnostics),
                Measures = measures,
                PartitionKeys = partitionKeys,
                SpatialExtent = SpatialExtentMapper.Map(schema, options.EnableSpatialRfc0048, diagnostics)
            },
            endpoints.Select(x => new EndpointBinding(x.Id, schema.PhysicalName) { PartitionLayout = partitionLayout }).ToArray(),
            QualityRules: QualityMapper.Map(schema.Quality, new QualityTarget(schema.Name), $"schema/{schema.Name}/quality", diagnostics, new DataSchema(fields)),
            Extensions: MapCustomProperties(schema.CustomProperties, schema.TagEntries))
        { Semantics = ReadSemantics(schema.CustomProperties, $"schema/{schema.Name}", diagnostics) };
    }

    private SemanticMetadata? ReadSemantics(IEnumerable<CustomProperty> properties, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (!options.EnableSemanticReferences) return null;
        var matches = properties.Where(p => p.Vendor == "packata" && p.Property == SemanticMetadata.ExtensionProperty).ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length != 1 || matches[0].Value is not string value)
        {
            diagnostics.Add(new("SEMANTIC_REFERENCE", MappingSeverity.Error, path, "Expected one Packata semantic reference string."));
            return null;
        }
        return SemanticMetadata.Read(value, path, diagnostics);
    }
    private static DataRelationship? MapRelationship(Relationship relationship, string sourceAsset,
        string? sourceField, ICollection<MappingDiagnostic> diagnostics)
    {
        var from = ParseReferences(relationship.From, sourceAsset, sourceField);
        var to = ParseReferences(relationship.To, null, null);
        if (from is null || to is null || from.Value.Fields.Length != to.Value.Fields.Length)
        {
            diagnostics.Add(new("ODCS003", MappingSeverity.Warning, $"schema/{sourceAsset}/relationships",
                $"Relationship '{relationship.Id ?? "<unnamed>"}' has an unsupported reference path."));
            return null;
        }

        if (relationship.Type != "foreignKey")
        {
            diagnostics.Add(new("ODCS002", MappingSeverity.Warning, $"schema/{sourceAsset}/relationships",
                $"Relationship type '{relationship.Type}' was retained but will not be provisioned as a foreign key."));
        }

        return new(from.Value.Fields, to.Value.Asset, to.Value.Fields, relationship.Id,
            relationship.Type, MapCustomProperties(relationship.CustomProperties));
    }

    private static (string Asset, string[] Fields)? ParseReferences(object? value, string? defaultAsset, string? defaultField)
    {
        IEnumerable<object?> entries = value is IEnumerable<object?> list ? list : [value];
        var fields = new List<string>();
        string? asset = null;
        foreach (var entry in entries)
        {
            var parsed = ReadReference(entry, defaultAsset, defaultField);
            if (parsed is not { } target || (asset is not null && asset != target.Asset)) return null;
            asset = target.Asset;
            fields.Add(target.Field);
        }
        return asset is null ? null : (asset, fields.ToArray());
    }

    private static (string Asset, string Field)? ReadReference(object? entry, string? defaultAsset, string? defaultField)
    {
        if (entry is not (null or string)) return null;
        var parsed = ParseReference((string?)entry, defaultAsset, defaultField);
        if (parsed is not { } target || string.IsNullOrEmpty(target.Asset) || string.IsNullOrEmpty(target.Field)) return null;
        return (target.Asset, target.Field);
    }

    private static (string? Asset, string? Field)? ParseReference(string? value,
        string? defaultAsset, string? defaultField)
    {
        if (string.IsNullOrWhiteSpace(value))
            return defaultAsset is null ? null : (defaultAsset, defaultField);
        var fragment = value.IndexOf('#');
        if (fragment >= 0)
        {
            var target = ParseLocalReference(Uri.UnescapeDataString(value[(fragment + 1)..]), null);
            if (target is null || string.IsNullOrWhiteSpace(target.Value.Asset)) return null;
            return fragment == 0 ? target : (value[..fragment] + "#/schema/" + Uri.EscapeDataString(target.Value.Asset), target.Value.Field);
        }
        return ParseLocalReference(value, defaultAsset);
    }

    private static (string? Asset, string? Field)? ParseLocalReference(string value, string? defaultAsset)
    {
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 4 && parts[0].Equals("schema", StringComparison.OrdinalIgnoreCase)
            && parts[2].Equals("properties", StringComparison.OrdinalIgnoreCase))
            return (UnescapeReferenceName(parts[1]), UnescapeReferenceName(parts[3]));
        if (value.Contains('/')) return null;
        parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            >= 2 => (parts[^2], parts[^1]),
            1 when defaultAsset is not null => (defaultAsset, parts[0]),
            _ => null
        };
    }

    private static string UnescapeReferenceName(string name) => name.Replace("~1", "/").Replace("~0", "~");

    private DataField MapField(SchemaProperty property, string path, ICollection<MappingDiagnostic> diagnostics, string assetId,
        IReadOnlyList<string> fieldPath, PhysicalTypeContext? sourceContext)
    {
        ReportProperties(property.CustomProperties, path, diagnostics);
        DescriptorNumbers.Report(property.Examples, path + "/examples", diagnostics);
        var domain = MapValueDomain(property, path, diagnostics);
        var constraints = MapConstraints(property, path, diagnostics);
        if (domain?.AllowedValues is not null)
            constraints = constraints.Where(value => value.Kind != "enum").ToArray();
        var mapped = new DataField(
            property.Name,
            GetLogicalTypeName(property.LogicalType),
            property.PhysicalType,
            GetFormat(property.LogicalType),
            property.Required ?? false,
            constraints,
            QualityRules: QualityMapper.Map(property.Quality, new QualityTarget(assetId, fieldPath), $"{path}/quality", diagnostics),
            Children: property.Properties.Select(child => MapField(child, $"{path}/properties/{child.Name}", diagnostics, assetId, [..fieldPath, child.Name], sourceContext)).ToArray(),
            Extensions: MapFieldExtensionMetadata(property),
            PhysicalName: property.PhysicalName,
            Description: property.Description,
            Nullable: property.Nullable ?? false,
            Items: property.Items is null ? null : MapField(property.Items, $"{path}/items", diagnostics, assetId, [..fieldPath, "[]"], sourceContext),
            ValueDomain: domain,
            Map: property.Map is null ? null : new DataMap(
                MapField(property.Map.Key, path + "/map/key", diagnostics, assetId, [..fieldPath, "key"], sourceContext),
                MapField(property.Map.Value, path + "/map/value", diagnostics, assetId, [..fieldPath, "value"], sourceContext)))
        {
            Spatial = MapSpatial(property, path, diagnostics),
            Unit = MapUnit(property, path, diagnostics),
            Measurement = MapMeasurement(property, path, diagnostics),
            StableId = property.Id,
            Semantics = ReadSemantics(property.CustomProperties, path, diagnostics),
            PartitionKey = property is { Partitioned: null, PartitionKeyPosition: null } ? null
                : new(property.Partitioned, property.PartitionKeyPosition, path),
            PhysicalTypeContext = MapPhysicalTypeContext(property, sourceContext, path, diagnostics)
        };
        SpatialDeclarations.CheckPhysicalContext(mapped, path, diagnostics);
        return ApplyColumnDefault(mapped, property.CustomProperties, path, diagnostics);
    }

    private SpatialDescriptor? MapSpatial(SchemaProperty property, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        var spatial = SpatialRfc0048Mapper.Map(GetLogicalTypeName(property.LogicalType), property.DeclaredLogicalTypeOptions,
            options.EnableSpatialRfc0048, path, diagnostics, property.PhysicalType);
        if (spatial?.Encoding is not (SpatialEncoding.Wkb or SpatialEncoding.Ewkb)) return spatial;

        var transport = property.CustomProperties.LastOrDefault(entry =>
            entry.Property == "wkbTransport" && entry.Vendor == "packata");
        return transport is null ? spatial : spatial with { TextTransport = transport.Value as string };
    }

    private MeasurementDescriptor? MapMeasurement(SchemaProperty property, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        object? Read(Packata.AdapterMapping.BindingSelector? selector)
        {
            if (selector is null) return null;
            var entries = property.CustomProperties.Where(entry => selector.Matches(entry.Property, entry.Vendor)).ToArray();
            if (entries.Length > 1)
                diagnostics.Add(new("MEASUREMENT_DUPLICATE", MappingSeverity.Error, path, $"Duplicate measurement property '{selector.BuiltInProperty}'."));
            return entries.Length == 0 ? null : entries[0].Value ?? new object();
        }
        return Packata.Measurements.MeasurementValidation.Read(GetLogicalTypeName(property.LogicalType),
            Read(bindings.Unit), Read(bindings.UnitReference), Read(bindings.QuantityKind), path, diagnostics, options.MeasurementVocabulary);
    }
    private string? MapUnit(SchemaProperty property, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (options.EnableUcumUnits || property.Unit is null) return property.Unit;
        diagnostics.Add(new("ODCS_UNIT", MappingSeverity.Warning, path + "/unit",
            "Property unit was retained in the native descriptor. Enable RFC-0069 to map it canonically."));
        return null;
    }

    private PhysicalTypeContext? MapPhysicalTypeContext(SchemaProperty property, PhysicalTypeContext? sourceContext,
        string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (property.PhysicalType is null) return null;
        var declaration = bindings.PhysicalTypeContext is { } selector
            ? property.CustomProperties.LastOrDefault(entry => selector.Matches(entry.Property, entry.Vendor))?.Value : null;
        return SpatialDeclarations.PhysicalContext(declaration, sourceContext, path, diagnostics);
    }

    private DataField ApplyColumnDefault(DataField field, CustomProperties properties,
        string path, ICollection<MappingDiagnostic> diagnostics)
    {
        var defaults = properties.SelectMany((entry, index) =>
        {
            var isExpression = bindings.DefaultExpression?.Matches(entry.Property, entry.Vendor) == true;
            var selector = isExpression ? bindings.DefaultExpression : bindings.DefaultValue;
            return selector is not null && selector.Matches(entry.Property, entry.Vendor)
                ? new[] { (isExpression, entry.Property!, $"{path}/customProperties/{index}", entry.Value) }
                : [];
        });
        return ColumnDefaultDeclarations.Apply(field, defaults, path, diagnostics);
    }

    private static ValueDomain? MapValueDomain(SchemaProperty property, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (property.Enum is null) return null;
        var entries = new List<ValueOption>();
        for (var index = 0; index < property.Enum.Count; index++)
        {
            var entry = property.Enum[index];
            if (!ScalarValue.TryCreate(entry.Value, out var value) || value.Kind == ScalarKind.Null || !value.IsCompatibleWith(GetLogicalTypeName(property.LogicalType)))
            {
                diagnostics.Add(new("ODCS004", MappingSeverity.Warning, $"{path}/enum/{index}/value",
                    "The enum value is non-scalar, outside the supported scalar range, or incompatible with the field type; the original constraint and metadata were retained without a scalar domain."));
                return null;
            }
            var metadata = EnumMetadataSnapshot.Entry(entry).Where(pair => pair.Key is not ("value" or "label" or "description"));
            entries.Add(new ValueOption(value, entry.Label, entry.Description,
                ExtensionMetadata.For("odcs", metadata.ToDictionary(pair => pair.Key, pair => pair.Value))));
        }
        try
        {
            if (entries.Count == 0) throw new ArgumentException("ODCS enum requires at least one entry.");
            return new ValueDomain(entries, entries.Select(entry => entry.Value));
        }
        catch (ArgumentException exception)
        {
            diagnostics.Add(new("ODCS004", MappingSeverity.Warning, $"{path}/enum", exception.Message));
            return null;
        }
    }

    private static IReadOnlyList<DataConstraint> MapConstraints(SchemaProperty property, string path,
        ICollection<MappingDiagnostic> diagnostics)
    {
        var constraints = new List<DataConstraint>();
        if (property.PrimaryKey) constraints.Add(new("primaryKey", true));
        if (property.Unique == true) constraints.Add(new("unique", true));
        AddRangeAndLengthConstraints(property.LogicalType, constraints);
        foreach (var (key, raw) in property.RetainedBounds)
        {
            constraints.Add(new(key, raw));
            DescriptorNumbers.ReportRetained(raw, $"{path}/logicalTypeOptions/{key}", diagnostics, constraint: true);
        }
        if (property.DeclaredLogicalTypeOptions is { } options)
            AddDeclaredOptions(property, options, constraints);
        if (property.Enum is { Count: > 0 })
            constraints.Add(new("enum", property.Enum.Select(value => MetadataSnapshot.CopyValue(value.Value)).ToArray()));
        return constraints;
    }

    private static void AddDeclaredOptions(SchemaProperty property, IReadOnlyDictionary<string, object> options,
        List<DataConstraint> constraints)
    {
        if (property.LogicalType is NumberLogicalType or IntegerLogicalType)
            AddMultipleOf(property, options, constraints);
        var timezone = property.LogicalType switch
        {
            TimestampLogicalType timestamp => timestamp.Timezone,
            TimeLogicalType time => time.Timezone,
            _ => null
        };
        foreach (var key in new[] { "timezone", "defaultTimezone", "integerWidth", "signed", "precision" })
        {
            if (options.TryGetValue(key, out var value) && !constraints.Any(c => c.Kind == key))
            {
                constraints.Add(new(key, key == "timezone" && timezone is bool declaredTimezone
                    ? declaredTimezone : MetadataSnapshot.CopyValue(value)));
            }
        }
    }

    private static void AddMultipleOf(SchemaProperty property, IReadOnlyDictionary<string, object> options, List<DataConstraint> constraints)
    {
        if (property.RetainedBounds.ContainsKey("multipleOf") || !options.TryGetValue("multipleOf", out var raw)) return;
        var text = Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture);
        if (text is null || !DescriptorNumbers.TryDecimal(text, out var step) || step <= 0)
            throw new ArgumentException("NUM005: logicalTypeOptions.multipleOf must be an exact positive decimal.");
        constraints.Add(new("multipleOf", step));
    }

    private static void ReportProperties(CustomProperties entries, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        for (var index = 0; index < entries.Count; index++)
            DescriptorNumbers.Report(entries[index].Value, $"{path}/customProperties/{index}/value", diagnostics);
    }

    private static Dictionary<string, object?> MapFieldExtensions(SchemaProperty property)
    {
        var extensions = MapStorageMetadata(property);
        if (property.Examples is not null) extensions["examples"] = MetadataSnapshot.CopyValue(property.Examples);
        if (property.CustomProperties.Count > 0)
            extensions["customProperties"] = MapCustomPropertyValues(property.CustomProperties);
        if (property.Enum is not null)
            extensions["enum"] = EnumMetadataSnapshot.Copy(property.Enum);
        if (property.TagEntries is { HasKeyValueTags: true } tags)
            extensions["tags"] = tags.Snapshot();
        return extensions;
    }

    private static Dictionary<string, object?> MapStorageMetadata(SchemaProperty property)
    {
        var extensions = new Dictionary<string, object?>();
        if (property.Classification is not null) extensions["classification"] = property.Classification;
        if (property.Partitioned is not null) extensions["partitioned"] = property.Partitioned;
        if (property.PartitionKeyPosition is not null)
            extensions["partitionKeyPosition"] = property.PartitionKeyPosition;
        return extensions;
    }

    private static ExtensionMetadata MapFieldExtensionMetadata(SchemaProperty property)
    {
        var extensions = MapFieldExtensions(property);
        if (property.LogicalType is UnknownLogicalType { Type: "geometry" or "geography" }
            && property.DeclaredLogicalTypeOptions is { } logicalOptions)
        {
            extensions["logicalTypeOptions"] = MetadataSnapshot.CopyDictionary(logicalOptions.Select(
                pair => new KeyValuePair<string, object?>(pair.Key, pair.Value)));
        }
        return extensions.Count == 0 ? ExtensionMetadata.Empty : ExtensionMetadata.For("odcs", extensions);
    }

    private static void AddRangeAndLengthConstraints(ILogicalType? logicalType,
        ICollection<DataConstraint> constraints)
    {
        switch (logicalType)
        {
            case StringLogicalType text:
                AddStringConstraints(text, constraints);
                break;
            case NumberLogicalType number:
                if (number.Precision is { } precision) constraints.Add(new("precision", precision));
                if (number.Scale is { } scale) constraints.Add(new("scale", scale));
                AddNumberConstraints(number.Minimum, number.Maximum, number.ExclusiveMinimum,
                    number.ExclusiveMaximum, constraints);
                break;
            case IntegerLogicalType integer:
                AddNumberConstraints(integer.Minimum, integer.Maximum, integer.ExclusiveMinimum,
                    integer.ExclusiveMaximum, constraints);
                break;
            case ArrayLogicalType array:
                AddArrayConstraints(array, constraints);
                break;
            case ObjectLogicalType obj:
                AddObjectConstraints(obj, constraints);
                break;
            case DateLogicalType date:
                AddNumberConstraints(date.Minimum, date.Maximum, date.ExclusiveMinimum,
                    date.ExclusiveMaximum, constraints);
                break;
            case TimestampLogicalType timestamp:
                AddNumberConstraints(timestamp.Minimum, timestamp.Maximum, timestamp.ExclusiveMinimum,
                    timestamp.ExclusiveMaximum, constraints);
                break;
            case TimeLogicalType time:
                AddNumberConstraints(time.Minimum, time.Maximum, time.ExclusiveMinimum,
                    time.ExclusiveMaximum, constraints);
                break;
        }
    }

    private static void AddStringConstraints(StringLogicalType text, ICollection<DataConstraint> constraints)
    {
        if (text.MinLength is not null) constraints.Add(new("minLength", text.MinLength));
        if (text.MaxLength is not null) constraints.Add(new("maxLength", text.MaxLength));
        if (!string.IsNullOrWhiteSpace(text.Pattern)) constraints.Add(new("pattern", text.Pattern));
    }

    private static void AddArrayConstraints(ArrayLogicalType array, ICollection<DataConstraint> constraints)
    {
        if (array.MinItems is not null) constraints.Add(new("minItems", array.MinItems));
        if (array.MaxItems is not null) constraints.Add(new("maxItems", array.MaxItems));
        if (array.UniqueItems) constraints.Add(new("uniqueItems", true));
    }

    private static void AddObjectConstraints(ObjectLogicalType obj, ICollection<DataConstraint> constraints)
    {
        if (obj.MinProperties is not null) constraints.Add(new("minProperties", obj.MinProperties));
        if (obj.MaxProperties is not null) constraints.Add(new("maxProperties", obj.MaxProperties));
        if (obj.Required.Length > 0) constraints.Add(new("required", obj.Required));
    }

    private static void AddNumberConstraints(object? minimum, object? maximum, bool exclusiveMinimum,
        bool exclusiveMaximum, ICollection<DataConstraint> constraints)
    {
        if (minimum is not null)
            constraints.Add(new(exclusiveMinimum ? "exclusiveMinimum" : "minimum", minimum));
        if (maximum is not null)
            constraints.Add(new(exclusiveMaximum ? "exclusiveMaximum" : "maximum", maximum));
    }

    private DataEndpoint MapEndpoint(BaseServer server)
    {
        var location = MapLocation(server);
        var formatName = GetFormatName(server);
        var encoding = (server as IEncodingAware)?.Encoding;
        var formatOptions = MapFormatOptions(server, formatName);

        return new DataEndpoint(
            server.Server,
            server.Description,
            MapEndpointKind(server),
            server.Environment,
            location,
            formatName is not null || encoding is not null
                ? new DataFormat(formatName, Encoding: encoding, Options: formatOptions)
                : null,
            MapCustomProperties(server.CustomProperties));
    }

    private static DataLocation MapLocation(BaseServer server) => server switch
    {
        LocalFilesServer local => new PathLocation([local.Path]),
        CustomServer custom when HasConnectionMetadata(custom) => MapCustomLocation(custom),
        ILocationAware located => new PathLocation([located.Location]),
        IHostAware hosted => MapHostedLocation(server, hosted),
        IDatabaseAware database => MapDatabaseLocation(server, database),
        _ => new ConnectionLocation(server.Type)
    };

    private static bool HasConnectionMetadata(CustomServer server) => server.Host is not null
        || server.Database is not null || server.Schema is not null || server.Catalog is not null
        || HasDatabaseUrl(server);

    private static bool HasDatabaseUrl(CustomServer server) => Uri.TryCreate(server.EndpointUrl, UriKind.Absolute, out var url)
        && url.Scheme is not ("http" or "https" or "file") && server.EndpointUrl!.Contains("://", StringComparison.Ordinal);

    private static ConnectionLocation MapCustomLocation(CustomServer server) => new(
        HasDatabaseUrl(server) ? new Uri(server.EndpointUrl!).Scheme : server.Type,
        server.Host, ConvertPort(server.Port), server.Database, server.Schema,
        server.EndpointUrl, server.Catalog);

    private static ConnectionLocation MapHostedLocation(BaseServer server, IHostAware hosted) => new(
        server.Type, hosted.Host, ConvertPort(hosted.Port), (server as IDatabaseAware)?.Database,
        (server as ISchemaAware)?.Schema, Catalog: (server as ICatalogAware)?.Catalog);

    private static ConnectionLocation MapDatabaseLocation(BaseServer server, IDatabaseAware database) => new(
        server.Type, Database: database.Database, Namespace: (server as ISchemaAware)?.Schema,
        Catalog: (server as ICatalogAware)?.Catalog);

    private static string? GetFormatName(BaseServer server) => server switch
    {
        ApiServer api when api.CustomProperties.Where(property => property.Vendor == "packata" && property.Property == "format").ToArray() is [{ Value: string format }] => format,
        IFormatAware formatted => formatted.Format,
        CustomServer custom => custom.Format,
        _ => null
    };

    private IReadOnlyDictionary<string, object?> MapFormatOptions(BaseServer server, string? formatName)
    {
        var options = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!IsDelimitedFormat(formatName) && formatName?.Trim().TrimStart('.').ToLowerInvariant() is not ("xls" or "xlsx")) return options;

        if (server is CustomServer { Delimiter: not null } custom)
            options["delimiter"] = custom.Delimiter;

        foreach (var selector in bindings.ForOwner(BindingOwner.Server))
        {
            var property = server.CustomProperties.LastOrDefault(entry => selector.Matches(entry.Property, entry.Vendor));
            if (property is not null) options[selector.BuiltInProperty] = property.Value;
        }

        return options;
    }

    private static bool IsDelimitedFormat(string? formatName) =>
        formatName?.Trim().TrimStart('.').ToLowerInvariant() is "csv" or "tsv" or "psv";

    private static ExtensionMetadata MapCustomProperties(CustomProperties? properties, TagEntries? tags = null)
    {
        var values = new Dictionary<string, object?>();
        if (properties is { Count: > 0 }) values["customProperties"] = MapCustomPropertyValues(properties);
        if (tags is { HasKeyValueTags: true }) values["tags"] = tags.Snapshot();
        return values.Count > 0 ? ExtensionMetadata.For("odcs", values) : ExtensionMetadata.Empty;
    }

    private static ExtensionMetadata MapTeamTags(Team? team, ExtensionMetadata extensions)
    {
        if (team is null) return extensions;

        var members = team.Members.Select(member => (member, tags: member.TagEntries))
            .Where(item => item.tags.HasKeyValueTags)
            .Select(item => MetadataSnapshot.CopyDictionary(new Dictionary<string, object?>
            {
                ["id"] = item.member.Id,
                ["username"] = item.member.Username,
                ["tags"] = item.tags.Snapshot()
            })).ToArray();
        var tags = team.TagEntries;
        if (!tags.HasKeyValueTags && members.Length == 0) return extensions;

        var values = extensions.TryGetNamespace("odcs", out var existing)
            ? new Dictionary<string, object?>(existing)
            : new Dictionary<string, object?>();
        values["team"] = MetadataSnapshot.CopyDictionary(new Dictionary<string, object?>
        {
            ["id"] = team.Id,
            ["name"] = team.Name,
            ["tags"] = tags.Snapshot(),
            ["members"] = members
        });
        return ExtensionMetadata.For("odcs", values);
    }

    private static Dictionary<string, object?>[] MapCustomPropertyValues(CustomProperties properties) =>
        properties.Select(x => new Dictionary<string, object?>
        {
            ["id"] = x.Id,
            ["property"] = x.Property,
            ["value"] = MetadataSnapshot.CopyValue(x.Value),
            ["description"] = x.Description,
            ["vendor"] = x.Vendor
        }).ToArray();

    private static int? ConvertPort(object? port)
        => port switch
        {
            int value => value,
            long value when value is >= int.MinValue and <= int.MaxValue => (int)value,
            string value when int.TryParse(value, out var parsed) => parsed,
            _ => null
        };

    private static AssetKind MapAssetKind(string? type)
        => type?.ToLowerInvariant() switch
        {
            "table" => AssetKind.Table,
            "view" => AssetKind.View,
            "topic" => AssetKind.Topic,
            "file" => AssetKind.File,
            "object" => AssetKind.Object,
            _ => AssetKind.Unknown
        };

    private static EndpointKind MapEndpointKind(BaseServer server)
        => server.Type.ToLowerInvariant() switch
        {
            "local" => EndpointKind.File,
            "s3" or "azure" => EndpointKind.ObjectStorage,
            "kafka" => EndpointKind.Stream,
            "api" => EndpointKind.Api,
            "custom" when server is CustomServer custom && HasDatabaseUrl(custom) => EndpointKind.Database,
            _ when server is IDatabaseAware || server is IHostAware => EndpointKind.Database,
            _ => EndpointKind.Unknown
        };

    private static string? GetLogicalTypeName(ILogicalType? type)
        => type switch
        {
            null or UnspecifiedLogicalType => null,
            UnknownLogicalType unknown => unknown.Type,
            StringLogicalType => "string",
            DateLogicalType => "date",
            TimestampLogicalType => "timestamp",
            TimeLogicalType => "time",
            NumberLogicalType => "number",
            IntegerLogicalType => "integer",
            ObjectLogicalType => "object",
            ArrayLogicalType => "array",
            BooleanLogicalType => "boolean",
            MapLogicalType => "map",
            VectorLogicalType => "vector",
            _ => null
        };

    private static string? GetFormat(ILogicalType? type)
        => type switch
        {
            StringLogicalType value => value.Format,
            DateLogicalType value => value.Format,
            TimestampLogicalType value => value.Format,
            TimeLogicalType value => value.Format,
            NumberLogicalType value => value.Format,
            IntegerLogicalType value => value.Format,
            _ => null
        };
}
