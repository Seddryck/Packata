using System.Text;
using Packata.Core.Contracts;
using Packata.Core.Storage;
using Packata.DataPackage.Mapping;
using Packata.DataPackage.Serialization;
using Packata.DataPackage.Serialization.Json;
using Packata.DataPackage.Validation;
using Packata.OpenDataContract.Mapping;
using YamlDotNet.RepresentationModel;

namespace Packata.Application;

/// <summary>Shared descriptor parsing, mapping and validation for interactive and command-line hosts.</summary>
public sealed record ContractDocument(object NativeDocument, YamlMappingNode Root)
{
    public Uri? BaseUri { get; init; }
    public ContractMappingOptions MappingOptions { get; init; } = ContractMappingOptions.Default;
    public string Format => NativeDocument is Packata.DataPackage.DataPackage ? "datapackage" : "odcs";

    private readonly YamlMappingNode _root = Root;
    private readonly Lazy<YamlMappingNode>? _fullRoot;

    public YamlMappingNode Root
    {
        get => _fullRoot?.Value ?? _root;
        init
        {
            _root = value;
            _fullRoot = null;
        }
    }

    private ContractDocument(object nativeDocument, YamlMappingNode metadata, string originalText)
        : this(nativeDocument, metadata)
        => _fullRoot = new(() => ParseRoot(originalText));

    public static ContractDocument Parse(string text, string format = "auto", Uri? baseUri = null)
    {
        if (format == "odcs" || !text.TrimStart().StartsWith('{'))
            return Parse(ContractSyntax.Parse(text), format, baseUri);

        var descriptor = JsonDescriptor.Parse(text);
        var metadata = ParseRoot(descriptor.Metadata);
        if (Products.ProductDocumentService.Recognizes(metadata))
            throw new FormatException("ODPS data products require product operations.");
        if (DescriptorFormat.Identify(metadata, format) == "odcs")
            return Parse(ContractSyntax.Parse(text), format, baseUri);

        using var context = new DescriptorContainer(baseUri ?? new Uri(Path.GetFullPath(".") + Path.DirectorySeparatorChar));
        var native = new Packata.DataPackage.DataPackageFactory().LoadFromJson(descriptor, context);
        var document = descriptor.Payloads.Count == 0
            ? new ContractDocument(native, metadata)
            : new ContractDocument(native, metadata, text);
        return document with { BaseUri = context.BaseUri };
    }

    public static ContractDocument Parse(ContractSyntax syntax, string format = "auto", Uri? baseUri = null)
    {
        var text = syntax.Text;
        var root = syntax.Root;
        if (Products.ProductDocumentService.Recognizes(root) || format == "odps")
            throw new FormatException("ODPS data products require product operations.");
        var odcs = DescriptorFormat.Identify(root, format) == "odcs";
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(text));
        var context = new DescriptorContainer(baseUri ?? new Uri(Path.GetFullPath(".") + Path.DirectorySeparatorChar));
        var serializationFormat = text.TrimStart().StartsWith('{') ? SerializationFormat.Json : SerializationFormat.Yaml;
        object native = odcs
            ? new Packata.OpenDataContract.DataContractFactory().LoadFromStream(content, context)
            : new Packata.DataPackage.DataPackageFactory().LoadFromStream(content, context, serializationFormat);
        return new(native, root) { BaseUri = context.BaseUri };
    }

    /// <summary>Reads bounded source syntax independently of native model deserialization.</summary>
    public static YamlMappingNode ParseRoot(string text)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(text));
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode root)
            throw new FormatException("A contract must contain one mapping document.");
        var visited = 0;
        EnsureBounded(root, new HashSet<YamlNode>(ReferenceEqualityComparer.Instance), 0, ref visited);
        return root;
    }

    /// <summary>Content-based recognition. File suffixes alone do not identify a contract.</summary>
    public static bool Recognizes(YamlMappingNode root) =>
        (Child(root, "kind") as YamlScalarNode)?.Value == "DataContract"
        || (Child(root, "apiVersion") as YamlScalarNode)?.Value?.StartsWith("v3.", StringComparison.Ordinal) == true
        || Child(root, "resources") is YamlSequenceNode
        || (Child(root, "profile") as YamlScalarNode)?.Value?.Contains("data-package", StringComparison.OrdinalIgnoreCase) == true;

    public static YamlNode? Child(YamlNode? node, string name) => node is YamlMappingNode map
        && map.Children.TryGetValue(new YamlScalarNode(name), out var child) ? child : null;

    private static void EnsureBounded(YamlNode node, HashSet<YamlNode> ancestors, int depth, ref int visited)
    {
        if (depth > 64 || ++visited > 100_000 || !ancestors.Add(node)) throw new FormatException("Descriptor expansion is too large, deep or cyclic.");
        if (node is YamlMappingNode map)
            foreach (var child in map.Children.Values) EnsureBounded(child, ancestors, depth + 1, ref visited);
        else if (node is YamlSequenceNode sequence)
            foreach (var child in sequence.Children) EnsureBounded(child, ancestors, depth + 1, ref visited);
        ancestors.Remove(node);
    }

    public MappingResult<DataContract> Map() => NativeDocument switch
    {
        Packata.DataPackage.DataPackage package => package.ToCanonicalContract(MappingOptions.DataPackage),
        Packata.OpenDataContract.DataContract contract => contract.ToCanonicalContract(MappingOptions.Odcs),
        _ => throw new NotSupportedException()
    };

    public static IReadOnlyList<MappingDiagnostic> Validate(object native)
        => new ContractDocument(native, new YamlMappingNode()).Validate();

    public IReadOnlyList<MappingDiagnostic> Validate() => Validate(Map());

    internal IReadOnlyList<MappingDiagnostic> Validate(MappingResult<DataContract> mapping)
    {
        if (NativeDocument is Packata.DataPackage.DataPackage package)
        {
            return DataPackageValidator.Validate(package).Issues.Select(issue =>
                new MappingDiagnostic(issue.Code, MappingSeverity.Error, issue.Path, issue.Message))
                .Concat(mapping.Diagnostics.Where(diagnostic => IsColumnDefaultDiagnostic(diagnostic)
                    || diagnostic.Code.StartsWith("NUM", StringComparison.Ordinal)
                    || diagnostic.Code.StartsWith("SPATIAL_", StringComparison.Ordinal))).ToArray();
        }

        var odcs = (Packata.OpenDataContract.DataContract)NativeDocument;
        var diagnostics = new List<MappingDiagnostic>();
        foreach (var (path, value) in new[] { ("id", odcs.Id), ("version", odcs.Version), ("status", odcs.Status) })
            if (string.IsNullOrWhiteSpace(value))
                diagnostics.Add(new("ODCSV001", MappingSeverity.Error, "$." + path, "A non-empty value is required."));
        if (odcs.Kind != "DataContract")
            diagnostics.Add(new("ODCSV002", MappingSeverity.Error, "$.kind", "kind must be DataContract."));
        if (odcs.ApiVersion != "v3.2.0")
            diagnostics.Add(new("ODCSV003", MappingSeverity.Error, "$.apiVersion", "Supported ODCS apiVersion is v3.2.0."));
        diagnostics.AddRange(mapping.Diagnostics
            .Where(diagnostic => diagnostic.Code is "ODCS006" or "ODCS007" or "ODCS008" or "ODCS_SLA_SEMANTICS" or "ODCS_QUALITY_SCOPE" or "ODCS_QUALITY_POLICY" || IsColumnDefaultDiagnostic(diagnostic)
                || diagnostic.Code.StartsWith("NUM", StringComparison.Ordinal)
                || diagnostic.Code.StartsWith("SPATIAL_", StringComparison.Ordinal)));
        foreach (var retained in mapping.Diagnostics.Where(d => d.Code == "NUM003"))
            diagnostics.Add(new("NUM005", MappingSeverity.Error, retained.SourcePath, "Numeric validation would lose precision. " + retained.Message));
        return diagnostics;
    }

    private static bool IsColumnDefaultDiagnostic(MappingDiagnostic diagnostic)
        => diagnostic.Code is "DEFAULT001" or "DEFAULT002";

    // Descriptor parsing never opens resource data. The retained context makes later explicit reads
    // of relative paths use the descriptor's original location, including unsaved buffers.
    private sealed class DescriptorContainer(Uri baseUri) : IDocumentContainer
    {
        public Uri BaseUri { get; } = baseUri;
        public Task<Stream> OpenAsync(string relativePath)
        {
            var uri = new Uri(BaseUri, relativePath);
            if (!uri.IsFile) throw new NotSupportedException("Use a storage provider for remote resource reads.");
            return Task.FromResult<Stream>(File.OpenRead(uri.LocalPath));
        }
        public Task<bool> ExistsAsync(string relativePath)
        {
            var uri = new Uri(BaseUri, relativePath);
            return Task.FromResult(uri.IsFile && File.Exists(uri.LocalPath));
        }
        public void Dispose() { }
    }
}
