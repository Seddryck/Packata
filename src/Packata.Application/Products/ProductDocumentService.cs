using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Json.Schema;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.Core.Products;
using Packata.OpenDataContract;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Packata.Application.Products;

public sealed record ProductInspection(OdpsDocument? Document, DataProduct? Product, IReadOnlyList<MappingDiagnostic> Diagnostics)
{
    public bool Valid => Product is not null && Diagnostics.All(item => item.Severity != MappingSeverity.Error);
}

/// <summary>Reads and validates ODPS independently of contract documents.</summary>
public static class ProductDocumentService
{
    public const string Version = "v1.1.0";
    private const string SchemaUrl = "https://raw.githubusercontent.com/bitol-io/open-data-product-standard/04995037fc003ead1da27f65a40a09eb0664b591/schema/odps-json-schema-v1.1.0.json";
    public static DescriptorProfile SchemaProfile { get; } = new(SchemaUrl, "ODPS v1.1.0", "odps")
    {
        SchemaRevision = Version,
        UpstreamRevision = "04995037fc003ead1da27f65a40a09eb0664b591",
        UpstreamUrl = SchemaUrl
    };
    private static readonly Lazy<JsonSchema> Schema = new(() =>
    {
        using var stream = typeof(ProductDocumentService).Assembly.GetManifestResourceStream(
            "Packata.Application.Validation.Schemas.odps-json-schema-v1.1.0.json")!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        const string expectedHash = "B7EAE1AF15B3C6B18E5DFFAA2119212ACB38EC73286933C76D16C8712E0D90D1";
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedHash, StringComparison.Ordinal))
            throw new InvalidOperationException("The bundled ODPS schema checksum is invalid.");
        return JsonSchema.FromText(Encoding.UTF8.GetString(bytes));
    });
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public static bool Recognizes(YamlMappingNode root) =>
        (ContractDocument.Child(root, "kind") as YamlScalarNode)?.Value == "DataProduct";

    public static ProductInspection Inspect(string text, CancellationToken cancellationToken = default)
    {
        if (Encoding.UTF8.GetByteCount(text) > 4 * 1024 * 1024)
            return Failure("VAL_SIZE", "$", "The ODPS document exceeds the 4 MiB size limit.");
        var syntax = DescriptorSyntaxValidation.Validate(text, cancellationToken);
        if (!syntax.Valid)
        {
            return new(null, null, syntax.Diagnostics.Select(item =>
                new MappingDiagnostic(item.Code, item.Severity, item.SourcePath, item.Message)).ToArray());
        }
        JsonObject root;
        try { root = syntax.JsonRoot ?? DescriptorValidation.ProjectYaml(syntax.Syntax!.Root); }
        catch (Exception exception) when (exception is FormatException or ArgumentException or JsonException)
        {
            return Failure("VAL_PARSE", "$", "The ODPS document must contain JSON-compatible YAML values.");
        }
        return Inspect(syntax, root, cancellationToken);
    }

    internal static ProductInspection Inspect(SyntaxValidationResult syntax, JsonObject root, CancellationToken cancellationToken)
    {
        if (!Recognizes(syntax.Syntax!.Root)) return Failure("ODPS_KIND", "$/kind", "Expected kind DataProduct.");
        if (DescriptorValidation.Text(root["apiVersion"]) != Version)
            return Failure("ODPS_VERSION", "$/apiVersion", "Supported ODPS apiVersion is v1.1.0.");
        cancellationToken.ThrowIfCancellationRequested();
        var instance = JsonSerializer.SerializeToElement(root);
        var evaluation = Schema.Value.Evaluate(instance,
            new EvaluationOptions { OutputFormat = OutputFormat.Hierarchical, RequireFormatValidation = true });
        // A URI or date containing an unresolved variable cannot be format-checked yet.
        // Keep all other assertions and preserve the original document values.
        var findings = SchemaDiagnostics.Project(Schema.Value, evaluation, instance, SchemaProfile,
            deferFormat: value => value.ValueKind == JsonValueKind.String &&
                OdcsVariableResolver.ContainsReference(value.GetString()!))
            .Select(item => new MappingDiagnostic(item.Code, item.Severity, item.SourcePath, item.Message)).ToList();
        if (findings.Any(item => item.Severity == MappingSeverity.Error)) return new(null, null, findings);
        var native = root.Deserialize<OdpsDocument>(SerializerOptions)!;
        ValidatePorts(native, findings);
        return new(native, native.ToCanonicalProduct(), findings);
    }

    public static string Write(OdpsDocument document, bool json = false)
    {
        var root = JsonSerializer.SerializeToElement(document, SerializerOptions);
        if (json) return root.GetRawText();
        using var writer = new StringWriter();
        new YamlStream(new YamlDocument(ToYaml(root))).Save(writer, assignAnchors: false);
        return writer.ToString();
    }

    private static YamlNode ToYaml(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => new YamlMappingNode(element.EnumerateObject().Select(property =>
            new KeyValuePair<YamlNode, YamlNode>(new YamlScalarNode(property.Name) { Style = ScalarStyle.DoubleQuoted }, ToYaml(property.Value)))),
        JsonValueKind.Array => new YamlSequenceNode(element.EnumerateArray().Select(ToYaml)),
        JsonValueKind.String => new YamlScalarNode(element.GetString()) { Style = ScalarStyle.DoubleQuoted },
        _ => new YamlScalarNode(element.GetRawText()) { Style = ScalarStyle.Plain }
    };

    private static void ValidatePorts(OdpsDocument document, List<MappingDiagnostic> findings)
    {
        if (document.OutputPorts is not { Count: > 0 })
            findings.Add(new("ODPS_OUTPUT", MappingSeverity.Error, "$/outputPorts", "At least one output port is required."));
        Check(document.InputPorts ?? [], "$/inputPorts", findings);
        Check(document.OutputPorts ?? [], "$/outputPorts", findings);
        CheckManagementPorts(document.ManagementPorts ?? [], findings);
    }

    private static void CheckManagementPorts(IEnumerable<OdpsManagementPort> ports, List<MappingDiagnostic> findings)
    {
        var managementNames = new HashSet<string>(StringComparer.Ordinal);
        var managementIds = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var port in ports)
        {
            var path = $"$/managementPorts/{index++}";
            if (string.IsNullOrWhiteSpace(port.Name) || !managementNames.Add(port.Name))
                findings.Add(new("ODPS_PORT_NAME", MappingSeverity.Error, path + "/name", "A management port name must be non-empty and unique."));
            if (port.Id is not null && (string.IsNullOrWhiteSpace(port.Id) || !managementIds.Add(port.Id)))
                findings.Add(new("ODPS_PORT_ID", MappingSeverity.Error, path + "/id", "A declared management port ID must be non-empty and unique."));
        }
    }

    private static void Check(IEnumerable<OdpsInputPort> ports, string path, List<MappingDiagnostic> findings)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<(string, string?)>();
        var index = 0;
        foreach (var port in ports)
        {
            var item = $"{path}/{index++}";
            if (string.IsNullOrWhiteSpace(port.Name))
                findings.Add(new("ODPS_PORT_NAME", MappingSeverity.Error, item + "/name", "A non-empty port name is required."));
            if (!keys.Add((port.Name, port.Version)))
                findings.Add(new("ODPS_PORT_KEY", MappingSeverity.Error, item, "Duplicate port name and version."));
            if (port.Id is not null && (string.IsNullOrWhiteSpace(port.Id) || !ids.Add(port.Id)))
                findings.Add(new("ODPS_PORT_ID", MappingSeverity.Error, item + "/id", "A declared port ID must be non-empty and unique within its direction."));
        }
    }

    private static ProductInspection Failure(string code, string path, string message) =>
        new(null, null, [new(code, MappingSeverity.Error, path, message)]);
}
