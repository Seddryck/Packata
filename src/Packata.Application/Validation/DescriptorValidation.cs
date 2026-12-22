using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Numerics;
using Json.Schema;
using Packata.Core.Contracts;
using Packata.OpenDataContract.Mapping;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Packata.Application.Validation;

[Flags]
public enum ValidationLayers { None = 0,
    Schema = 1,
    Semantic = 2 }
public enum ValidationState { Passed,
    Failed,
    Skipped }
public enum ValidationPrerequisiteStatus { Satisfied,
    Failed }
public sealed record ValidationFinding(ValidationLayers Layer, string Code, MappingSeverity Severity, string SourcePath, string Message);
public sealed record LayerValidation(ValidationLayers Layer, ValidationState State, string? Reason = null)
{
    public bool Executed => State != ValidationState.Skipped;
    /// <summary>Partial execution may still fail a declaration prerequisite; hosts must not infer this from diagnostic codes.</summary>
    /// <value>
    /// Partial execution may still fail a declaration prerequisite; hosts must not infer this from diagnostic codes.
    /// </value>
    public ValidationPrerequisiteStatus Prerequisites { get; init; } = State == ValidationState.Skipped
        ? ValidationPrerequisiteStatus.Failed : ValidationPrerequisiteStatus.Satisfied;
}
public sealed record DescriptorValidationReport(IReadOnlyList<LayerValidation> Layers, IReadOnlyList<ValidationFinding> Diagnostics, DescriptorProfile? Profile = null)
{
    /// <summary>Source syntax retained for host-specific diagnostic locations.</summary>
    /// <value>
    /// Source syntax retained for host-specific diagnostic locations.
    /// </value>
    public ContractSyntax? Syntax { get; init; }
    public string? Format { get; init; }
    public DescriptorProfile? BaseProfile { get; init; }
    public IReadOnlyList<DescriptorProfile> Extensions { get; init; } = [];
    public bool? OfficialSchemaValid { get; init; }
    public bool? AllowLegacySlaUnits { get; init; }
    public OdcsSchemaRevision? SchemaRevision { get; init; }
    public IReadOnlyList<SyntaxDiagnostic> SyntaxDiagnostics { get; init; } = [];

    public bool Valid => Layers.Count > 0 && Layers.All(layer => layer.State == ValidationState.Passed
        && layer.Prerequisites == ValidationPrerequisiteStatus.Satisfied)
        && Diagnostics.All(finding => finding.Severity != MappingSeverity.Error);
}

/// <summary>Offline validation of original YAML/JSON, before native defaults or coercion.</summary>
public static class DescriptorValidation
{
    // Deliberately explicit: adding an enum member must not change default behavior.
    public const ValidationLayers DefaultLayers = ValidationLayers.Schema | ValidationLayers.Semantic;

    public static DescriptorValidationReport Validate(string text, string format = "auto",
        ValidationLayers layers = DefaultLayers, Uri? baseUri = null, CancellationToken cancellationToken = default)
        => Validate(text, format, layers, baseUri, cancellationToken, ContractMappingOptions.Default);

    public static DescriptorValidationReport Validate(string text, string format, ValidationLayers layers,
        Uri? baseUri, CancellationToken cancellationToken, ContractMappingOptions mappingOptions)
        => Validate(text, format, layers, baseUri, cancellationToken, mappingOptions, schemaRevision: null);

    public static DescriptorValidationReport Validate(string text, string format, ValidationLayers layers,
        Uri? baseUri, CancellationToken cancellationToken, ContractMappingOptions mappingOptions, string? schemaRevision)
    {
        ArgumentNullException.ThrowIfNull(mappingOptions);
        cancellationToken.ThrowIfCancellationRequested();
        var selected = SelectLayers(format, layers);
        if (schemaRevision is not null && !layers.HasFlag(ValidationLayers.Schema))
            return RevisionFailure(ValidationLayers.Semantic, "A schema revision requires schema validation.");

        if (format == "odps" && System.Text.Encoding.UTF8.GetByteCount(text) > 4 * 1024 * 1024)
        {
            return new(selected.Select(layer => new LayerValidation(layer, ValidationState.Skipped, "Source size prerequisite failed.")).ToArray(),
                [new(ValidationLayers.None, "VAL_SIZE", MappingSeverity.Error, "$", "The ODPS document exceeds the 4 MiB size limit.")])
            { Format = "odps" };
        }

        var syntaxCheck = DescriptorSyntaxValidation.Validate(text, cancellationToken);
        var root = Project(syntaxCheck);
        cancellationToken.ThrowIfCancellationRequested();
        if (root is null) return ParsingFailure(syntaxCheck, format, selected);

        var syntax = syntaxCheck.Syntax!;
        if (DescriptorFormat.Identify(syntax.Root, format) == "odps")
            return ValidateProduct(syntaxCheck, root, selected, schemaRevision, cancellationToken);
        var report = Execute(root, syntax, format, selected, baseUri, cancellationToken, mappingOptions, schemaRevision);
        cancellationToken.ThrowIfCancellationRequested();
        return report with { Syntax = syntax, Format = DescriptorFormat.Identify(syntax.Root, format) };
    }

    private static DescriptorValidationReport ValidateProduct(SyntaxValidationResult syntaxCheck, JsonObject root,
        ValidationLayers[] selected, string? schemaRevision, CancellationToken cancellationToken)
    {
        if (schemaRevision is not null)
            return RevisionFailure(ValidationLayers.Schema, "ODCS revision selection is unavailable for ODPS.", selected);
        var product = Products.ProductDocumentService.Inspect(syntaxCheck, root, cancellationToken);
        var findings = product.Diagnostics.Select(ProductFinding).ToArray();
        var schemaFailed = findings.Any(item => item.Layer == ValidationLayers.Schema && item.Severity == MappingSeverity.Error);
        var results = selected.Select(layer => layer == ValidationLayers.Semantic && schemaFailed
            ? new LayerValidation(layer, ValidationState.Skipped, "ODPS semantic validation requires a schema-valid document.")
            : Outcome(layer, findings.Where(item => item.Layer == layer).ToArray())).ToArray();
        var reported = findings.Where(item => selected.Contains(item.Layer)
            || (schemaFailed && item.Layer == ValidationLayers.Schema)).ToArray();
        return new(results, reported, Products.ProductDocumentService.SchemaProfile)
        {
            Syntax = syntaxCheck.Syntax,
            Format = "odps",
            BaseProfile = Products.ProductDocumentService.SchemaProfile,
            OfficialSchemaValid = product.Document is not null
        };
    }

    private static ValidationFinding ProductFinding(MappingDiagnostic item)
        => new(item.Code is "ODPS_OUTPUT" or "ODPS_PORT_NAME" or "ODPS_PORT_KEY" or "ODPS_PORT_ID"
                ? ValidationLayers.Semantic : ValidationLayers.Schema,
            item.Code, item.Severity, item.SourcePath, item.Message);

    private static ValidationLayers[] SelectLayers(string format, ValidationLayers layers)
    {
        if (format is not ("auto" or "odcs" or "datapackage" or "odps")) throw new ArgumentException("Unknown input format.", nameof(format));
        if (layers == ValidationLayers.None || (layers & ~DefaultLayers) != 0) throw new ArgumentOutOfRangeException(nameof(layers));
        return new[] { ValidationLayers.Schema, ValidationLayers.Semantic }.Where(layer => layers.HasFlag(layer)).ToArray();
    }

    private static JsonObject? Project(SyntaxValidationResult syntaxCheck)
    {
        if (!syntaxCheck.Valid) return null;
        try { return Read(syntaxCheck); }
        catch (Exception exception) when (exception is YamlException or FormatException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static DescriptorValidationReport ParsingFailure(SyntaxValidationResult syntaxCheck, string format, ValidationLayers[] selected)
    {
        var findings = selected.Select(layer => new ValidationFinding(layer, "VAL_PARSE", MappingSeverity.Error, "$",
            "A single, bounded YAML/JSON mapping with unique string keys is required.")).ToArray();
        var results = selected.Select(layer => new LayerValidation(layer, ValidationState.Skipped, "Parsing prerequisite failed.")).ToArray();
        var detected = format == "auto" ? null : format;
        if (syntaxCheck.Syntax is { } syntax) detected = DescriptorFormat.Identify(syntax.Root, format);
        return new(results, findings) { Syntax = syntaxCheck.Syntax, SyntaxDiagnostics = syntaxCheck.Diagnostics, Format = detected };
    }

    private sealed record SelectedProfile(DescriptorProfile? Effective, DescriptorProfile? Base,
        IReadOnlyList<DescriptorProfile> Extensions, OdcsSchemaRevision? Revision, bool UseTagPreview);

    private static DescriptorValidationReport Execute(JsonObject root, ContractSyntax syntax, string format, ValidationLayers[] selected, Uri? baseUri,
        CancellationToken cancellationToken, ContractMappingOptions mappingOptions, string? requestedRevision)
    {
        var odcs = DescriptorFormat.Identify(syntax.Root, format) == "odcs";
        var revision = SelectRevision(root, odcs, selected, requestedRevision, out var revisionIssue);
        if (revisionIssue is not null) return RevisionFailure(ValidationLayers.Schema, revisionIssue, selected);

        var profile = SelectProfile(root, odcs, revision, requestedRevision is null, mappingOptions);
        var report = EvaluateLayers(root, syntax, format, selected, baseUri, cancellationToken, mappingOptions, profile,
            SelectionIssue(root, format, odcs, revision, profile.Base), odcs ? "$/apiVersion" : "$");
        return report with
        {
            BaseProfile = profile.Base, Extensions = profile.Extensions, SchemaRevision = revision,
            AllowLegacySlaUnits = odcs && mappingOptions.Odcs.EnableUcumUnits ? mappingOptions.Odcs.AllowLegacySlaUnits : null
        };
    }

    private static OdcsSchemaRevision? SelectRevision(JsonObject root, bool odcs, ValidationLayers[] selected,
        string? requestedRevision, out string? issue)
    {
        var apiVersion = Text(root["apiVersion"]);
        issue = null;
        if (requestedRevision is not null)
        {
            var revision = DescriptorProfiles.FindRevision(requestedRevision);
            issue = RevisionSelectionIssue(odcs, revision);
            return revision;
        }

        return odcs && selected.Contains(ValidationLayers.Schema)
            ? DescriptorProfiles.OdcsSchemaSnapshots.LastOrDefault(item => item.SpecificationVersion == apiVersion)
            : null;
    }

    private static SelectedProfile SelectProfile(JsonObject root, bool odcs, OdcsSchemaRevision? revision,
        bool useTagPreview, ContractMappingOptions options)
    {
        var profile = DescriptorProfiles.Select(root, odcs);
        var extensions = odcs ? DescriptorProfiles.SelectExtensions(options.Odcs) : [];
        if (profile is null) return new(null, null, extensions, revision, useTagPreview);
        var baseProfile = DescriptorProfiles.BaseProfile(profile, revision);
        return new(DescriptorProfiles.EffectiveProfile(useTagPreview ? profile with { SchemaRevision = revision?.Id } : baseProfile, extensions),
            baseProfile, extensions, revision, useTagPreview);
    }

    private static DescriptorValidationReport EvaluateLayers(JsonObject root, ContractSyntax syntax, string format, ValidationLayers[] selected,
        Uri? baseUri, CancellationToken cancellationToken, ContractMappingOptions options, SelectedProfile profile,
        string? selectionIssue, string selectionPath)
    {
        var findings = new List<ValidationFinding>();
        var results = new List<LayerValidation>();
        bool? officialSchemaValid = null;
        foreach (var layer in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (layer == ValidationLayers.Semantic && results.Any(result => result.Layer == ValidationLayers.Schema && result.State != ValidationState.Passed))
            {
                results.Add(new(layer, ValidationState.Skipped, "Schema validation failed; semantic validation requires a schema-valid descriptor."));
                continue;
            }

            if (selectionIssue is not null)
            {
                findings.Add(new(layer, "VAL_VERSION", MappingSeverity.Error, selectionPath, selectionIssue));
                results.Add(new(layer, ValidationState.Skipped, "Standard/version selection prerequisite failed."));
                continue;
            }

            var start = findings.Count;
            officialSchemaValid = EvaluateOfficialSchema(root, layer, profile.Revision) ?? officialSchemaValid;
            EvaluateLayer(layer, root, syntax, format, profile, baseUri, findings, options);
            results.Add(Outcome(layer, findings.Skip(start).ToArray()));
        }

        return new(results.AsReadOnly(), findings.Distinct().ToArray(), profile.Effective) { OfficialSchemaValid = officialSchemaValid };
    }

    private static bool? EvaluateOfficialSchema(JsonObject root, ValidationLayers layer, OdcsSchemaRevision? revision)
        => layer == ValidationLayers.Schema && revision is not null
            ? DescriptorProfiles.OfficialOdcsSchema(revision).Evaluate(JsonSerializer.SerializeToElement(root),
                new EvaluationOptions { RequireFormatValidation = true }).IsValid
            : null;

    private static string? RevisionSelectionIssue(bool odcs, OdcsSchemaRevision? revision)
    {
        if (!odcs) return "Schema revision selection is supported only for ODCS descriptors.";
        return revision is null ? "Unknown bundled ODCS schema revision. Use 'packata contract list' to list available revisions." : null;
    }

    private static DescriptorValidationReport RevisionFailure(ValidationLayers layer, string issue, ValidationLayers[]? selected = null)
        => new((selected ?? [layer]).Select(item => new LayerValidation(item, ValidationState.Skipped, "Schema revision selection prerequisite failed.")).ToArray(),
            [new(layer, "VAL_SCHEMA_REVISION", MappingSeverity.Error, "$", issue)]);

    private static LayerValidation Outcome(ValidationLayers layer, ValidationFinding[] current)
    {
        var prerequisiteFailed = current.Any(f => f.Code is "VAL_PREREQUISITE" or "SEM_STRUCTURE");
        return new(layer, current.Any(f => f.Severity == MappingSeverity.Error) ? ValidationState.Failed : ValidationState.Passed,
            prerequisiteFailed ? "Some declaration checks could not complete because structural prerequisites failed." : null)
        { Prerequisites = prerequisiteFailed ? ValidationPrerequisiteStatus.Failed : ValidationPrerequisiteStatus.Satisfied };
    }

    private static string? SelectionIssue(JsonObject root, string format, bool odcs, OdcsSchemaRevision? revision, DescriptorProfile? profile)
    {
        if (format == "auto" && odcs && root.ContainsKey("resources")) return "Ambiguous contract standard; select --input-format explicitly.";
        if (odcs && revision is not null && Text(root["apiVersion"]) != revision.SpecificationVersion)
            return $"The selected schema revision requires apiVersion '{revision.SpecificationVersion}'.";
        if (odcs && Text(root["apiVersion"]) != "v3.2.0") return "An explicit apiVersion of v3.2.0 is required; other ODCS versions are unsupported.";
        if (!odcs && profile is null)
            return "Unsupported Data Package profile URI. Select the official v2.0 profile or Packata Category Tables 1.0.0; profiles are never downloaded from the descriptor.";
        return null;
    }

    private static void EvaluateLayer(ValidationLayers layer, JsonObject root, ContractSyntax syntax, string format,
        SelectedProfile selection, Uri? baseUri, List<ValidationFinding> findings, ContractMappingOptions mappingOptions)
    {
        var profile = selection.Effective ?? throw new InvalidOperationException("Profile selection failed.");
        if (layer == ValidationLayers.Schema)
        {
            JsonSchema schema;
            try { schema = DescriptorProfiles.Schema(profile, selection.Extensions, selection.Revision, selection.UseTagPreview); }
            catch (SchemaProfileConflictException exception)
            {
                findings.Add(new(layer, "VAL_SCHEMA_PROFILE", MappingSeverity.Error, "$", exception.Message));
                return;
            }
            var instance = JsonSerializer.SerializeToElement(root);
            var evaluation = schema.Evaluate(instance,
                new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical, RequireFormatValidation = true });
            findings.AddRange(SchemaDiagnostics.Project(schema, evaluation, instance, profile));
            if (profile.Format == "odcs" && mappingOptions.Odcs.EnableSpatialRfc0048)
                ValidateSpatialDeclarations(instance, findings);
            if (profile.Format == "odcs" && mappingOptions.Odcs.EnableUcumUnits)
                OdcsSemanticValidation.ValidateSlaUnits(root, findings, layer, mappingOptions.Odcs.AllowLegacySlaUnits, mappingOptions.Odcs.EnableSlaSemanticsRfc0071);
            return;
        }
        if (profile.Format == "odcs") OdcsSemanticValidation.Validate(root, findings, mappingOptions.Odcs);
        NativeSemantics(syntax, format, baseUri, findings, profile.Format == "odcs", mappingOptions);
    }

    private static void ValidateSpatialDeclarations(JsonElement root, List<ValidationFinding> findings)
    {
        if (SpatialMember(root, "schema") is not { ValueKind: JsonValueKind.Array } schemas) return;
        var index = 0;
        foreach (var table in schemas.EnumerateArray())
        {
            var path = $"$/schema/{index++}";
            CheckSpatialExtent(table, path, findings);
            VisitSpatialProperties(table, path, findings);
        }
    }

    private static void CheckSpatialExtent(JsonElement table, string path, List<ValidationFinding> findings)
    {
        var extent = SpatialMember(table, "spatialExtent");
        if (extent.ValueKind == JsonValueKind.Undefined) return;
        var diagnostics = new List<MappingDiagnostic>();
        SpatialExtentMapper.Map(extent, path + "/spatialExtent", diagnostics);
        findings.AddRange(diagnostics.Select(issue => new ValidationFinding(ValidationLayers.Schema, issue.Code, issue.Severity,
            issue.SourcePath, issue.Message)));
    }

    private static void VisitSpatialProperties(JsonElement owner, string path, List<ValidationFinding> findings)
    {
        if (SpatialMember(owner, "properties") is not { ValueKind: JsonValueKind.Array } properties) return;
        var ordinal = 0;
        foreach (var field in properties.EnumerateArray())
            VisitSpatialField(field, $"{path}/properties/{ordinal++}", findings);
    }

    private static void VisitSpatialField(JsonElement field, string path, List<ValidationFinding> findings)
    {
        if (field.ValueKind != JsonValueKind.Object) return;
        CheckSpatialFieldCrs(field, path, findings);
        VisitSpatialProperties(field, path, findings);
        VisitSpatialField(SpatialMember(field, "items"), path + "/items", findings);
        var map = SpatialMember(field, "map");
        VisitSpatialField(SpatialMember(map, "key"), path + "/map/key", findings);
        VisitSpatialField(SpatialMember(map, "value"), path + "/map/value", findings);
    }

    private static void CheckSpatialFieldCrs(JsonElement field, string path, List<ValidationFinding> findings)
    {
        var logicalType = SpatialMember(field, "logicalType");
        var type = logicalType.ValueKind == JsonValueKind.String ? logicalType.GetString() : null;
        if (type is not ("geometry" or "geography"))
            return;

        var options = SpatialMember(field, "logicalTypeOptions");
        var crs = SpatialMember(options, "crs");
        var text = crs.ValueKind == JsonValueKind.String ? crs.GetString() : null;
        var encoding = SpatialMember(options, "encoding");
        var hint = encoding.ValueKind == JsonValueKind.String ? encoding.GetString() : null;
        CheckSpatialWarnings(field, crs, encoding, hint, path, findings);
        if (SpatialRfc0048Mapper.CheckCrs(type, crs.ValueKind != JsonValueKind.Undefined, text) is { } issue)
            findings.Add(new(ValidationLayers.Schema, issue.Code, MappingSeverity.Error, path + "/logicalTypeOptions/crs", issue.Message));
        if (hint == "geojson" && text is not null && SpatialCrs.Identity(text) != "OGC:CRS84")
        {
            findings.Add(new(ValidationLayers.Schema, "SPATIAL_OPTIONS", MappingSeverity.Error,
                path + "/logicalTypeOptions/crs", "GeoJSON requires OGC:CRS84."));
        }
        CheckSpatialBounds(SpatialMember(options, "bbox"), text ?? (hint == "geojson" ? "OGC:CRS84" : null), path, findings);
    }

    private static void CheckSpatialWarnings(JsonElement field, JsonElement crs, JsonElement encoding, string? hint,
        string path, List<ValidationFinding> findings)
    {
        if (crs.ValueKind == JsonValueKind.Undefined && hint is not ("ewkt" or "ewkb"))
        {
            findings.Add(new(ValidationLayers.Schema, "SPATIAL_CRS_UNSPECIFIED", MappingSeverity.Warning,
                path + "/logicalTypeOptions/crs", "Spatial CRS is unspecified."));
        }
        var physical = SpatialMember(field, "physicalType");
        if (SpatialRfc0048Mapper.RequiresEncodingHint(encoding.ValueKind != JsonValueKind.Undefined,
            physical.ValueKind == JsonValueKind.String ? physical.GetString() : null))
        {
            findings.Add(new(ValidationLayers.Schema, "SPATIAL_ENCODING_HINT", MappingSeverity.Warning,
                path + "/logicalTypeOptions/encoding", "Declare the serialization encoding for spatial values stored in a generic physical type."));
        }
    }

    private static void CheckSpatialBounds(JsonElement bbox, string? crs, string path, List<ValidationFinding> findings)
    {
        if (bbox.ValueKind != JsonValueKind.Array || bbox.GetArrayLength() is not (4 or 6 or 8)
            || !bbox.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out _))) return;

        var bounds = bbox.EnumerateArray().Select(item => item.GetDouble()).ToArray();
        if (!SpatialBounds.GeographicRange(bounds, crs))
        {
            findings.Add(new(ValidationLayers.Schema, "SPATIAL_OPTIONS", MappingSeverity.Error,
                path + "/logicalTypeOptions/bbox", "Spatial bbox bounds must be finite, ordered and within known CRS axis ranges."));
        }
    }

    private static JsonElement SpatialMember(JsonElement element, string key)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) ? value : default;

    private static void NativeSemantics(ContractSyntax syntax, string format, Uri? baseUri, List<ValidationFinding> findings, bool odcs, ContractMappingOptions mappingOptions)
    {
        try
        {
            var document = ContractDocument.Parse(syntax, format, baseUri) with { MappingOptions = mappingOptions };
            var mapping = document.Map();
            foreach (var finding in document.Validate(mapping))
            {
                findings.Add(new(ValidationLayers.Semantic, finding.Code, finding.Severity, finding.SourcePath,
                    ContractJson.Redact(finding.Message)));
            }

            if (!odcs) return;
            foreach (var finding in mapping.Diagnostics.Where(f => f.Code is "ODCS004" or "ODCS005" or "ODCS_QUALITY"))
            {
                findings.Add(new(ValidationLayers.Semantic, finding.Code,
                    finding.Code == "ODCS005" ? MappingSeverity.Error : finding.Severity,
                    finding.SourcePath, NormalizationMessage(finding.Code)));
            }
        }
        catch (Exception exception) when (exception is YamlException or FormatException or InvalidOperationException or ArgumentException or OverflowException or NullReferenceException or NotSupportedException or InvalidCastException)
        {
            findings.Add(new(ValidationLayers.Semantic, "VAL_PREREQUISITE", MappingSeverity.Error, "$",
                "Native declaration checks could not complete; check declaration shapes and logical type options."));
        }
    }

    private static string NormalizationMessage(string code) => code switch
    {
        "ODCS005" => "SLA declaration cannot be normalized.",
        "ODCS004" => "Unsupported SLA declaration; retained without evaluation.",
        _ => "Quality declaration has normalization limitations; no rule was executed."
    };

    internal static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject Read(SyntaxValidationResult syntaxCheck)
    {
        return syntaxCheck.JsonRoot ?? ProjectYaml((syntaxCheck.Syntax ?? throw new FormatException()).Root);
    }

    internal static JsonObject ProjectYaml(YamlMappingNode root) => (JsonObject)Convert(root)!;

    private static JsonNode? Convert(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(pair => new KeyValuePair<string, JsonNode?>(
            pair.Key is YamlScalarNode key ? key.Value ?? "" : throw new FormatException(), Convert(pair.Value)))),
        YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(Convert).ToArray()),
        YamlScalarNode scalar => Scalar(scalar),
        _ => throw new FormatException()
    };

    private static JsonNode? Scalar(YamlScalarNode scalar)
    {
        var value = scalar.Value ?? "";
        var explicitTag = !scalar.Tag.IsEmpty && !scalar.Tag.IsNonSpecific;
        if (StringScalar(scalar, explicitTag)) return JsonValue.Create(value);
        if (NullScalar(value) && (!explicitTag || scalar.Tag == "tag:yaml.org,2002:null")) return null;
        return NonNullScalar(scalar, value, explicitTag);
    }

    private static bool StringScalar(YamlScalarNode scalar, bool explicitTag)
        => scalar.Tag == "tag:yaml.org,2002:str" || (!explicitTag && scalar.Style is not (ScalarStyle.Plain or ScalarStyle.Any));

    private static bool NullScalar(string value) => value is "" or "~" || value.Equals("null", StringComparison.OrdinalIgnoreCase);

    private static JsonNode? NonNullScalar(YamlScalarNode scalar, string value, bool explicitTag)
    {
        if (bool.TryParse(value, out var boolean) && (!explicitTag || scalar.Tag == "tag:yaml.org,2002:bool")) return JsonValue.Create(boolean);
        // YAML 1.2 core numeric spellings, retaining numeric kinds rather than treating
        // quoted codes as numbers. Only JSON-compatible finite scalar values are accepted.
        if (NumericTag(scalar, explicitTag) && NumericScalar(value) is { } number) return number;
        if (explicitTag || NonFiniteNumbers.Contains(value.ToLowerInvariant())) throw new FormatException();
        return JsonValue.Create(value);
    }

    private static readonly HashSet<string> NonFiniteNumbers = [".inf", "+.inf", "-.inf", ".nan"];
    private static bool NumericTag(YamlScalarNode scalar, bool explicitTag)
        => !explicitTag || scalar.Tag == "tag:yaml.org,2002:int" || scalar.Tag == "tag:yaml.org,2002:float";

    private static JsonNode? NumericScalar(string value)
    {
        var timeout = TimeSpan.FromMilliseconds(100);
        if (Regex.IsMatch(value, @"^0[ox][0-9a-fA-F]+$", RegexOptions.None, timeout)) return RadixScalar(value);
        if (Regex.IsMatch(value, @"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$", RegexOptions.None, timeout))
        {
            var normalized = value.TrimStart('+');
            normalized = Regex.Replace(normalized, @"^(-?)0+(?=[0-9])", "$1", RegexOptions.None, timeout);
            normalized = Regex.Replace(normalized, @"^(-?)\.", "${1}0.", RegexOptions.None, timeout);
            normalized = Regex.Replace(normalized, @"\.(?=[eE]|$)", ".0", RegexOptions.None, timeout);
            return JsonNode.Parse(normalized);
        }
        return null;
    }

    private static JsonNode? RadixScalar(string value)
    {
        var number = BigInteger.Zero;
        var radix = value[1] == 'o' ? 8 : 16;
        foreach (var character in value[2..])
        {
            var digit = char.IsDigit(character) ? character - '0' : char.ToLowerInvariant(character) - 'a' + 10;
            if (digit >= radix) throw new FormatException();
            number = (number * radix) + digit;
        }
        return JsonNode.Parse(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
