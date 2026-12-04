using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Numerics;
using Json.Schema;
using Packata.Core.Contracts;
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
        if (format is not ("auto" or "odcs" or "datapackage")) throw new ArgumentException("Unknown input format.", nameof(format));
        if (layers == ValidationLayers.None || (layers & ~DefaultLayers) != 0) throw new ArgumentOutOfRangeException(nameof(layers));
        var selected = new[] { ValidationLayers.Schema, ValidationLayers.Semantic }.Where(layer => layers.HasFlag(layer)).ToArray();
        JsonObject root;
        var syntaxCheck = DescriptorSyntaxValidation.Validate(text, cancellationToken);
        ContractSyntax syntax;
        try
        {
            if (!syntaxCheck.Valid) throw new FormatException();
            syntax = syntaxCheck.Syntax ?? throw new FormatException();
            root = Read(syntaxCheck);
        }
        catch (Exception exception) when (exception is YamlException or FormatException or JsonException or ArgumentException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ParsingFailure(syntaxCheck, format, selected);
        }

        var report = Execute(root, syntax, format, selected, baseUri, cancellationToken, mappingOptions, schemaRevision);
        cancellationToken.ThrowIfCancellationRequested();
        return report with { Syntax = syntax, Format = DescriptorFormat.Identify(syntax.Root, format) };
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

    private static DescriptorValidationReport Execute(JsonObject root, ContractSyntax syntax, string format,
        ValidationLayers[] selected, Uri? baseUri, CancellationToken cancellationToken, ContractMappingOptions mappingOptions, string? schemaRevision)
    {
        var findings = new List<ValidationFinding>();
        var results = new List<LayerValidation>();
        var odcs = DescriptorFormat.Identify(syntax.Root, format) == "odcs";
        var revisionIssue = RevisionIssue(schemaRevision, odcs, selected.Contains(ValidationLayers.Schema));
        var profile = revisionIssue is null ? DescriptorProfiles.Select(root, odcs, schemaRevision) : null;
        var extensions = odcs ? DescriptorProfiles.SelectExtensions(mappingOptions.Odcs) : [];
        var effective = profile is null ? null : DescriptorProfiles.EffectiveProfile(profile, extensions);
        bool? officialSchemaValid = null;
        var selectionIssue = SelectionIssue(root, format, odcs, profile);
        foreach (var layer in selected)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (revisionIssue is not null)
            {
                findings.Add(new(layer, "VAL_SCHEMA_REVISION", MappingSeverity.Error, "$", revisionIssue));
                results.Add(new(layer, ValidationState.Skipped, "Schema revision selection prerequisite failed."));
                continue;
            }
            if (layer == ValidationLayers.Semantic && results.Any(result => result.Layer == ValidationLayers.Schema && result.State != ValidationState.Passed))
            {
                results.Add(new(layer, ValidationState.Skipped, "Schema validation failed; semantic validation requires a schema-valid descriptor."));
                continue;
            }
            if (selectionIssue is not null)
            {
                findings.Add(new(layer, "VAL_VERSION", MappingSeverity.Error, odcs ? "$/apiVersion" : "$",
                    selectionIssue));
                results.Add(new(layer, ValidationState.Skipped, "Standard/version selection prerequisite failed."));
                continue;
            }
            var start = findings.Count;
            var chosen = effective ?? throw new InvalidOperationException("Profile selection failed.");
            if (layer == ValidationLayers.Schema && profile?.SchemaRevision is { } revision)
                officialSchemaValid = DescriptorProfiles.OfficialOdcsSchema(revision).Evaluate(JsonSerializer.SerializeToElement(root),
                    new EvaluationOptions { RequireFormatValidation = true }).IsValid;
            EvaluateLayer(layer, root, syntax, format, chosen, extensions, baseUri, findings, mappingOptions);
            results.Add(Outcome(layer, findings.Skip(start).ToArray()));
        }
        return new(results.AsReadOnly(), findings.Distinct().ToArray(), effective)
        {
            BaseProfile = profile, Extensions = extensions, OfficialSchemaValid = officialSchemaValid,
            AllowLegacySlaUnits = odcs && mappingOptions.Odcs.EnableUcumUnits ? mappingOptions.Odcs.AllowLegacySlaUnits : null
        };
    }

    private static LayerValidation Outcome(ValidationLayers layer, ValidationFinding[] current)
    {
        var prerequisiteFailed = current.Any(f => f.Code is "VAL_PREREQUISITE" or "SEM_STRUCTURE");
        return new(layer, current.Any(f => f.Severity == MappingSeverity.Error) ? ValidationState.Failed : ValidationState.Passed,
            prerequisiteFailed ? "Some declaration checks could not complete because structural prerequisites failed." : null)
        { Prerequisites = prerequisiteFailed ? ValidationPrerequisiteStatus.Failed : ValidationPrerequisiteStatus.Satisfied };
    }

    private static string? RevisionIssue(string? schemaRevision, bool odcs, bool validatesSchema)
    {
        if (schemaRevision is null) return null;
        if (!validatesSchema) return "--schema-revision requires schema validation.";
        if (!odcs) return "--schema-revision is only supported for ODCS contracts.";
        if (!DescriptorProfiles.OdcsSchemaRevisions.Contains(schemaRevision, StringComparer.Ordinal))
            return "Unknown ODCS schema revision. Run 'packata contract list' to list bundled revisions.";
        return null;
    }

    private static string? SelectionIssue(JsonObject root, string format, bool odcs, DescriptorProfile? profile)
    {
        if (format == "auto" && odcs && root.ContainsKey("resources")) return "Ambiguous contract standard; select --input-format explicitly.";
        if (odcs && Text(root["apiVersion"]) != "v3.2.0") return "An explicit apiVersion of v3.2.0 is required; other ODCS versions are unsupported.";
        if (!odcs && profile is null)
            return "Unsupported Data Package profile URI. Select the official v2.0 profile or Packata Category Tables 1.0.0; profiles are never downloaded from the descriptor.";
        return null;
    }

    private static void EvaluateLayer(ValidationLayers layer, JsonObject root, ContractSyntax syntax, string format,
        DescriptorProfile profile, IReadOnlyList<DescriptorProfile> extensions, Uri? baseUri, List<ValidationFinding> findings,
        ContractMappingOptions mappingOptions)
    {
        if (layer == ValidationLayers.Schema)
        {
            var schema = DescriptorProfiles.Schema(profile, extensions);
            var instance = JsonSerializer.SerializeToElement(root);
            var evaluation = schema.Evaluate(instance,
                new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical, RequireFormatValidation = true });
            findings.AddRange(SchemaDiagnostics.Project(schema, evaluation, instance, profile));
            if (profile.Format == "odcs" && mappingOptions.Odcs.EnableUcumUnits)
                OdcsSemanticValidation.ValidateSlaUnits(root, findings, layer, mappingOptions.Odcs.AllowLegacySlaUnits);
            return;
        }
        if (profile.Format == "odcs") OdcsSemanticValidation.Validate(root, findings, mappingOptions.Odcs);
        NativeSemantics(syntax, format, baseUri, findings, profile.Format == "odcs", mappingOptions);
    }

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
        return syntaxCheck.JsonRoot ?? Convert((syntaxCheck.Syntax ?? throw new FormatException()).Root) as JsonObject
            ?? throw new FormatException("A mapping is required.");
    }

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
