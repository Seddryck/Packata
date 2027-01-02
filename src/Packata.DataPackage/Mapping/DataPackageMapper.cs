using System.Collections;
using Newtonsoft.Json.Linq;
using Packata.AdapterMapping;
using Packata.Core.Contracts;
using Native = Packata.DataPackage;

namespace Packata.DataPackage.Mapping;

/// <summary>Maps the native Data Package v2 model to Packata's standards-neutral model.</summary>
public sealed class DataPackageMapper : IDataContractMapper<Native.DataPackage>
{
    private const string SourceNamespace = "datapackage";
    private readonly bool enableSemanticReferences;
    private readonly BindingSelector? defaultValue;
    private readonly BindingSelector? defaultExpression;
    private readonly BindingSelector? physicalTypeContext;
    private readonly BindingSelector? unit;
    private readonly BindingSelector? unitReference;
    private readonly BindingSelector? quantityKind;
    private readonly Packata.Measurements.MeasurementVocabulary? measurementVocabulary;

    public DataPackageMapper()
        : this(DataPackageMappingOptions.Default) { }

    public DataPackageMapper(DataPackageMappingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        defaultValue = Resolve("defaultValue", options.DefaultValue);
        defaultExpression = Resolve("defaultExpression", options.DefaultExpression);
        physicalTypeContext = Resolve("physicalTypeContext", options.PhysicalTypeContext);
        unit = Resolve("unit", options.Unit);
        unitReference = Resolve("unitReference", options.UnitReference);
        quantityKind = Resolve("quantityKind", options.QuantityKind);
        measurementVocabulary = options.MeasurementVocabulary;
        enableSemanticReferences = options.EnableSemanticReferences;
        BindingSelector.CheckCollisions([defaultValue, defaultExpression, physicalTypeContext, unit, unitReference, quantityKind]);
    }

    private static BindingSelector? Resolve(string property, DataPackageBindingOverride? replacement)
        => replacement is { IsDisabled: true } ? null : BindingSelector.Resolve($"field.{property}", property, replacement?.Property);

    public MappingResult<DataContract> Map(Native.DataPackage document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var diagnostics = new List<MappingDiagnostic>();
        var assets = new List<DataAsset>();
        var endpoints = new List<DataEndpoint>();
        var categoryTables = document.Resources.Select((resource, index) => (resource, table: ValueDomainMapper.Table(resource, $"$.resources[{index}]", diagnostics)))
            .ToDictionary(item => item.resource, item => item.table);

        for (var index = 0; index < document.Resources.Count; index++)
        {
            assets.Add(MapResource(document, index, categoryTables, endpoints, diagnostics));
        }

        var id = document.Id ?? document.Name;
        if (string.IsNullOrWhiteSpace(id))
        {
            id = "data-package";
            diagnostics.Add(new("DP002", MappingSeverity.Warning, "$.name",
                "The package has no id or name; 'data-package' was generated."));
        }

        var contract = new DataContract(
            new ContractIdentity(id, document.Name, document.Version),
            new ContractMetadata(document.Title, document.Description, Tags: document.Keywords),
            assets, endpoints,
            new ContractGovernance(
                Ownership: MapOwnership(document.Contributors),
                Terms: document.Licenses.Count == 0 ? null : new TermsOfUse(
                    string.Join(", ", document.Licenses.Select(x => x.Name ?? x.Title ?? x.Path))),
                References: MapReferences(document)),
            ExtensionMetadata.For(SourceNamespace, new Dictionary<string, object?>
            {
                ["profile"] = document.Profile,
                ["created"] = document.Created == default ? null : document.Created,
                ["image"] = document.Image,
                ["sources"] = document.Sources
            }));
        return new MappingResult<DataContract>(contract, diagnostics);
    }

    private DataAsset MapResource(Native.DataPackage document, int index,
        IReadOnlyDictionary<Native.Resource, CategoryTableDefinition?> categoryTables, List<DataEndpoint> endpoints, List<MappingDiagnostic> diagnostics)
    {
        var resource = document.Resources[index];
        var sourcePath = $"$.resources[{index}]";
        var assetId = resource.Name;
        if (string.IsNullOrWhiteSpace(assetId))
        {
            assetId = $"resource-{index + 1}";
            diagnostics.Add(new("DP001", MappingSeverity.Warning, $"{sourcePath}.name",
                $"The resource has no name; '{assetId}' was generated."));
        }

        var bindings = new List<EndpointBinding>();
        var endpoint = MapEndpoint(resource, assetId, sourcePath, diagnostics);
        if (endpoint is not null)
        {
            endpoints.Add(endpoint);
            bindings.Add(new EndpointBinding(endpoint.Id));
        }

        return new DataAsset(
            assetId, resource.Title ?? assetId,
            resource.Dialect?.Table ?? resource.Name,
            resource.Description, MapAssetKind(resource),
            MapSchema(resource.Schema, assetId, document, categoryTables, sourcePath, diagnostics,
                endpoint is null ? null : SpatialDeclarations.SourceContext([endpoint])), bindings,
            Extensions: ExtensionMetadata.For(SourceNamespace, ResourceExtensions(resource)), CategoryTable: categoryTables[resource])
        { Semantics = enableSemanticReferences ? SemanticMetadata.Read(resource.SemanticReferences, sourcePath, diagnostics) : null };
    }

    private static DataEndpoint? MapEndpoint(Native.Resource resource, string assetId,
        string sourcePath, ICollection<MappingDiagnostic> diagnostics)
    {
        DataLocation location;
        EndpointKind kind;
        if (resource.Connection is not null)
        {
            var url = resource.Connection.ConnectionUrl;
            var parsed = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
            var database = resource.Dialect as Native.TableDatabaseDialect;
            location = new ConnectionLocation(parsed?.Scheme ?? "unknown", parsed?.Host,
                parsed is { IsDefaultPort: false } ? parsed.Port : null,
                parsed?.AbsolutePath.Trim('/'), database?.Namespace, url);
            kind = EndpointKind.Database;
        }
        else if (resource.Paths.Count > 0)
        {
            location = new PathLocation(resource.Paths.Select(path => path.Value).ToArray());
            kind = EndpointKind.File;
        }
        else if (resource.HasData)
        {
            // Access through Resource.Data exposes mutable rows. Map those rows if already materialized.
            location = resource.InlineJson is { IsMaterialized: false } json
                ? new InlineLocation(json, NormalizeInlineValue)
                : new InlineLocation(NormalizeInlineValue(resource.Data));
            kind = EndpointKind.Inline;
        }
        else
        {
            diagnostics.Add(new("DP003", MappingSeverity.Warning, sourcePath,
                "The resource has no path, connection, or inline data and has no canonical endpoint."));
            return null;
        }

        return new DataEndpoint($"{assetId}-endpoint", resource.Title ?? resource.Name, kind, null, location,
            new DataFormat(resource.Format, resource.MediaType, resource.Encoding, resource.Compression,
                DialectOptions(resource.Dialect)),
            ExtensionMetadata.For(SourceNamespace, new Dictionary<string, object?>
            {
                ["kind"] = resource.Kind,
                ["profile"] = resource.Profile,
                ["bytes"] = resource.Bytes,
                ["hash"] = resource.Hash
            }));
    }

    private DataSchema? MapSchema(Native.Schema? schema, string assetId, Native.DataPackage package,
        IReadOnlyDictionary<Native.Resource, CategoryTableDefinition?> categoryTables,
        string sourcePath, ICollection<MappingDiagnostic> diagnostics, PhysicalTypeContext? sourceContext)
    {
        if (schema is null) return null;
        var fields = schema.Fields.Select((field, index) =>
            MapField(field, index, package, categoryTables, sourcePath, diagnostics, sourceContext) with
            {
                Required = schema.FieldsMatch is Native.FieldsMatching.Exact or Native.FieldsMatching.Equal or Native.FieldsMatching.Subset
                || schema.PrimaryKey?.Contains(field.Name, StringComparer.Ordinal) == true
            }).ToArray();
        var relationships = (schema.ForeignKeys ?? []).Select(foreignKey =>
            MapRelationship(foreignKey, assetId, package, sourcePath, diagnostics)).ToArray();

        return new DataSchema(fields, schema.PrimaryKey, relationships,
            ExtensionMetadata.For(SourceNamespace, new Dictionary<string, object?>
            {
                ["profile"] = schema.Profile,
                ["fieldsMatch"] = schema.FieldsMatch.ToString(),
                ["uniqueKeys"] = schema.UniqueKeys,
                ["missingValues"] = schema.MissingValues,
                ["missingValueTokens"] = schema.MissingValues?.Select(value => value.Value).ToArray(),
                ["metrics"] = schema.Metrics
            }), AllowAdditionalProperties: schema.FieldsMatch is Native.FieldsMatching.Subset or Native.FieldsMatching.Partial,
            EnforcePropertyOrder: schema.FieldsMatch == Native.FieldsMatching.Exact)
        {
            UniqueKeys = schema.UniqueKeys?.Select(key => (IReadOnlyList<string>)key.ToArray()).ToArray() ?? [],
        };
    }

    private DataField MapField(Native.Field field, int index, Native.DataPackage package,
        IReadOnlyDictionary<Native.Resource, CategoryTableDefinition?> categoryTables, string sourcePath,
        ICollection<MappingDiagnostic> diagnostics, PhysicalTypeContext? sourceContext)
    {
        var name = field.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"field-{index + 1}";
            diagnostics.Add(new("DP004", MappingSeverity.Warning,
                $"{sourcePath}.schema.fields[{index}].name", $"The field has no name; '{name}' was generated."));
        }
        var constraints = MapConstraints(field);
        var location = $"{sourcePath}.schema.fields[{index}]";
        foreach (var constraint in constraints)
            DescriptorNumbers.Report(constraint.Value, $"{location}.constraints.{constraint.Kind}", diagnostics, constraint: true);
        DescriptorNumbers.Report(NormalizeInlineValue(field.Example), $"{location}.example", diagnostics);
        if (field.CustomProperties is { } entries)
        {
            for (var i = 0; i < entries.Count; i++)
                DescriptorNumbers.Report(NormalizeInlineValue(entries[i]?.Value), $"{location}.packata:customProperties[{i}].value", diagnostics);
        }
        var domain = ValueDomainMapper.Field(field, package, categoryTables, $"{sourcePath}.schema.fields[{index}]", diagnostics);
        if (domain?.AllowedValues is not null)
            constraints = constraints.Where(value => value.Kind != "enum").ToArray();
        var mapped = new DataField(name, field.Type, PhysicalType: field.PhysicalType, Format: field.Format,
            Required: field.Constraints?.Get<Native.RequiredConstraint>()?.Value == true,
            Nullable: field.Constraints?.Get<Native.RequiredConstraint>()?.Value != true,
            Constraints: constraints,
            Extensions: ExtensionMetadata.For(SourceNamespace, FieldExtensions(field)),
            PhysicalName: field.PhysicalName ?? name,
            Description: field.Description,
            ValueDomain: domain, Language: field.Language)
        {
            Spatial = SpatialDeclarations.DataPackage(field.Type, field.Format),
            Semantics = enableSemanticReferences ? SemanticMetadata.Read(field.SemanticReferences, sourcePath, diagnostics) : null,
            Measurement = MapMeasurement(field, $"{sourcePath}.schema.fields[{index}]", diagnostics),
            PhysicalTypeContext = MapPhysicalTypeContext(field, sourceContext, $"{sourcePath}.schema.fields[{index}]", diagnostics)
        };
        SpatialDeclarations.CheckPhysicalContext(mapped, $"{sourcePath}.schema.fields[{index}]", diagnostics);
        if (mapped.Spatial is { } spatial)
            SpatialDeclarations.CheckRfc0048Content(spatial, $"{sourcePath}.schema.fields[{index}]", diagnostics);
        var fieldPath = $"{sourcePath}.schema.fields[{index}] ({name})";
        return ApplyColumnDefault(mapped, field, index, sourcePath, fieldPath, diagnostics);
    }

    private MeasurementDescriptor? MapMeasurement(Native.Field field, string path, ICollection<MappingDiagnostic> diagnostics)
    {
        object? Read(BindingSelector? selector, object? native)
        {
            if (selector is null) return null;
            if (selector.Property == selector.BuiltInProperty) return NormalizeInlineValue(native);
            var matches = (field.CustomProperties ?? []).Where(property => selector.Matches(property.Property)).ToArray();
            if (matches.Length > 1)
                diagnostics.Add(new("MEASUREMENT_DUPLICATE", MappingSeverity.Error, path, $"Duplicate measurement property '{selector.Property}'."));
            return matches.Length == 0 ? null : NormalizeInlineValue(matches[0].Value) ?? new object();
        }
        return Packata.Measurements.MeasurementValidation.Read(field.Type, Read(unit, field.Unit),
            Read(unitReference, field.UnitReference), Read(quantityKind, field.QuantityKind), path, diagnostics, measurementVocabulary);
    }
    private PhysicalTypeContext? MapPhysicalTypeContext(Native.Field field, PhysicalTypeContext? sourceContext,
        string path, ICollection<MappingDiagnostic> diagnostics)
    {
        if (field.PhysicalType is null) return null;
        var declaration = physicalTypeContext is { } selector
            ? field.CustomProperties?.LastOrDefault(property => selector.Matches(property.Property))?.Value : null;
        return SpatialDeclarations.PhysicalContext(NormalizeInlineValue(declaration), sourceContext, path, diagnostics);
    }

    private DataField ApplyColumnDefault(DataField mapped, Native.Field field, int index, string sourcePath,
        string fieldPath, ICollection<MappingDiagnostic> diagnostics)
    {
        var defaults = (field.CustomProperties ?? []).SelectMany((property, propertyIndex) =>
        {
            if (property is null) return [];
            var isExpression = defaultExpression?.Matches(property.Property) == true;
            var selector = isExpression ? defaultExpression : defaultValue;
            if (selector is null || !selector.Matches(property.Property)) return [];
            var path = selector.Property == selector.BuiltInProperty ? fieldPath
                : $"{sourcePath}.schema.fields[{index}].packata:customProperties[{propertyIndex}]";
            return new[] { (isExpression, property.Property!, path, NormalizeInlineValue(property.Value)) };
        });
        return ColumnDefaultDeclarations.Apply(mapped, defaults, fieldPath, diagnostics);
    }

    internal static DataConstraint[] MapConstraints(Native.Field field)
    {
        var constraints = field.Constraints is null ? [] : Enumerable.Range(0, field.Constraints.Count)
            .Select(index => field.Constraints[index]).Select(MapConstraint)
            .Where(value => value is not null).Cast<DataConstraint>().ToArray();
        return field.Categories is { Count: > 0 } && !constraints.Any(value => value.Kind == "enum")
            ? [.. constraints, new DataConstraint("enum", field.Categories.Select(CategoryValue).ToArray())]
            : constraints;
    }

    private static DataRelationship MapRelationship(Native.ForeignKey foreignKey, string assetId,
        Native.DataPackage package, string sourcePath, ICollection<MappingDiagnostic> diagnostics)
    {
        var target = foreignKey.Reference?.Resource;
        if (string.IsNullOrWhiteSpace(target))
        {
            target = assetId;
        }
        else if (!package.Resources.Any(resource => resource.Name == target))
        {
            diagnostics.Add(new("DP005", MappingSeverity.Warning, $"{sourcePath}.schema.foreignKeys",
                $"Foreign key target resource '{target}' is not present in the package."));
        }

        return new(foreignKey.Fields, target, foreignKey.Reference?.Fields ?? []);
    }

    private static object CategoryValue(Native.ICategory category) => category.Value;

    private static DataConstraint? MapConstraint(Native.Constraint constraint) => constraint switch
    {
        Native.RequiredConstraint => null,
        Native.UniqueConstraint x => new("unique", x.Value),
        Native.MinLengthConstraint x => new("minLength", x.Value),
        Native.MaxLengthConstraint x => new("maxLength", x.Value),
        Native.MinimumConstraint x => new("minimum", x.Value),
        Native.MaximumConstraint x => new("maximum", x.Value),
        Native.ExclusiveMinimumConstraint x => new("exclusiveMinimum", x.Value),
        Native.ExclusiveMaximumConstraint x => new("exclusiveMaximum", x.Value),
        Native.PatternConstraint x => new("pattern", x.Value),
        Native.EnumConstraint x => new("enum", MetadataSnapshot.CopyValue(x.Value)),
        Native.JsonSchemaConstraint x => new("jsonSchema", x.Value),
        Native.UnknownConstraint x => new(x.Name, x.Value),
        _ => new(constraint.GetType().Name, constraint.Value)
    };

    private static AssetKind MapAssetKind(Native.Resource resource) =>
        (resource.Type ?? resource.Kind)?.ToLowerInvariant() switch
        {
            "table" => AssetKind.Table,
            "view" => AssetKind.View,
            "file" => AssetKind.File,
            "object" => AssetKind.Object,
            _ when resource.Connection is not null => AssetKind.Table,
            _ when resource.Paths.Count > 0 => AssetKind.File,
            _ => AssetKind.Unknown
        };

    private static Ownership? MapOwnership(IEnumerable<Native.Contributor> contributors)
    {
        var values = contributors.ToArray();
        if (values.Length == 0) return null;
        return new Ownership(string.Join(", ", values.Select(x => x.Title ??
            string.Join(" ", new[] { x.GivenName, x.FamilyName }.Where(v => !string.IsNullOrWhiteSpace(v))))),
            values.SelectMany(x => x.Roles ?? []).Distinct().ToArray());
    }

    private static IReadOnlyList<AuthoritativeReference> MapReferences(Native.DataPackage package)
    {
        var values = new List<AuthoritativeReference>();
        if (!string.IsNullOrWhiteSpace(package.Homepage)) values.Add(new(package.Homepage, "homepage"));
        values.AddRange(package.Sources.Where(x => !string.IsNullOrWhiteSpace(x.Path))
            .Select(x => new AuthoritativeReference(x.Path!, "source", x.Title)));
        values.AddRange(package.Resources.Where(x => !string.IsNullOrWhiteSpace(x.Homepage))
            .Select(x => new AuthoritativeReference(x.Homepage!, "resource-homepage", x.Title)));
        values.AddRange(package.Resources.SelectMany(x => x.Sources).Where(x => !string.IsNullOrWhiteSpace(x.Path))
            .Select(x => new AuthoritativeReference(x.Path!, "source", x.Title)));
        return values;
    }

    private static IReadOnlyDictionary<string, object?> ResourceExtensions(Native.Resource resource) =>
        new Dictionary<string, object?>
        {
            ["profile"] = resource.Profile,
            ["type"] = resource.Type,
            ["kind"] = resource.Kind,
            ["homepage"] = resource.Homepage,
            ["sources"] = resource.Sources,
            ["licenses"] = resource.Licenses,
            ["categoryFieldMap"] = resource.CategoryFieldMap is not { } map ? null : MetadataSnapshot.CopyDictionary(
                new Dictionary<string, object?> { ["value"] = map.Value, ["label"] = map.Label, ["labels"] = map.Labels, ["ordered"] = map.Ordered })
        };

    private static IReadOnlyDictionary<string, object?> FieldExtensions(Native.Field field)
    {
        var values = new Dictionary<string, object?>
        {
            ["title"] = field.Title,
            ["description"] = field.Description,
            ["language"] = field.Language,
            ["missingValues"] = field.MissingValues is null ? null : Array.AsReadOnly(field.MissingValues.Select(value => value.Value).ToArray()),
            ["example"] = NormalizeInlineValue(field.Example),
            ["rdfType"] = field.RdfType,
            ["packata:unit"] = NormalizeInlineValue(field.Unit),
            ["packata:unitReference"] = NormalizeInlineValue(field.UnitReference),
            ["packata:quantityKind"] = NormalizeInlineValue(field.QuantityKind),
            ["categories"] = CopyCategories(field.Categories),
            ["categoriesOrdered"] = field.CategoriesOrdered,
            ["customProperties"] = field.CustomProperties?.Where(property => property is not null).Select(property => new Dictionary<string, object?>
            {
                ["property"] = property.Property,
                ["value"] = NormalizeInlineValue(property.Value)
            }).ToArray()
        };
        if (field is Native.BooleanField boolean)
        {
            values["trueValues"] = boolean.TrueValues;
            values["falseValues"] = boolean.FalseValues;
        }
        return values;
    }

    private static object? CopyCategories(Native.CategoryCollection? categories)
    {
        if (categories is null) return null;
        if (categories.Reference is { } reference)
        {
            return MetadataSnapshot.CopyDictionary(new Dictionary<string, object?>
            { ["resource"] = reference.Resource, ["package"] = reference.Package, ["encodedAs"] = reference.EncodedAs });
        }

        return Array.AsReadOnly(categories.Select(category => category is Native.Category
            ? (object?)MetadataSnapshot.CopyDictionary(new Dictionary<string, object?> { ["value"] = category.Value, ["label"] = category.Label })
            : MetadataSnapshot.CopyValue(category.Value)).ToArray());
    }

    private static object? NormalizeInlineValue(object? value) => value switch
    {
        null => null,
        JValue scalar => scalar.Value,
        JObject map => map.Properties().ToDictionary(
            property => property.Name, property => NormalizeInlineValue(property.Value)),
        JArray sequence => sequence.Select(NormalizeInlineValue).ToArray(),
        IDictionary map => DictionaryEntries(map).ToDictionary(
            entry => entry.Key?.ToString() ?? string.Empty, entry => NormalizeInlineValue(entry.Value)),
        IEnumerable sequence when value is not string => sequence.Cast<object?>()
            .Select(NormalizeInlineValue).ToArray(),
        _ => value
    };

    private static IEnumerable<DictionaryEntry> DictionaryEntries(IDictionary map)
    {
        foreach (DictionaryEntry entry in map)
            yield return entry;
    }

    private static IReadOnlyDictionary<string, object?> DialectOptions(Native.TableDialect? dialect)
    {
        var values = new Dictionary<string, object?>();
        if (dialect is null) return values;
        values["dialectType"] = dialect.Type;
        values["dialectProfile"] = dialect.Profile;
        values["header"] = dialect.Header; values["headerRows"] = dialect.HeaderRows;
        values["headerJoin"] = dialect.HeaderJoin; values["commentRows"] = dialect.CommentRows;
        values["commentChar"] = dialect.CommentChar; values["delimiter"] = dialect.Delimiter;
        values["lineTerminator"] = dialect.LineTerminator; values["quoteChar"] = dialect.QuoteChar;
        values["doubleQuote"] = dialect.DoubleQuote; values["escapeChar"] = dialect.EscapeChar;
        values["nullSequence"] = dialect.NullSequence; values["skipInitialSpace"] = dialect.SkipInitialSpace;
        values["property"] = dialect.Property; values["itemType"] = dialect.ItemType;
        values["itemKeys"] = dialect.ItemKeys; values["sheetName"] = dialect.SheetName;
        values["sheetNumber"] = dialect.SheetNumber; values["table"] = dialect.Table;
        if (dialect is Native.TableDelimitedDialect delimited) values["headerRepeat"] = delimited.HeaderRepeat;
        if (dialect is Native.TableDatabaseDialect database) values["namespace"] = database.Namespace;
        return values;
    }
}
