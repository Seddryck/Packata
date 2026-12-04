using Packata.Application.Validation;
using YamlDotNet.RepresentationModel;

namespace Packata.Application.Resolution;

internal sealed record DefinitionDocument(string Path, ContractSyntax Syntax);

/// <summary>Per-operation source cache for explicitly addressed, bounded local YAML and JSON files.</summary>
internal sealed class LocalDefinitionSources(CancellationToken cancellationToken)
{
    private const int MaximumDocuments = 64;
    private const int MaximumTotalBytes = 16 * 1024 * 1024;
    private const int MaximumDocumentBytes = 4 * 1024 * 1024;
    private readonly Dictionary<string, Task<DefinitionDocument>> documents = new(PathComparer);
    private int totalBytes;

    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal Task<DefinitionDocument> ReadAsync(string path)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (documents.TryGetValue(path, out var cached)) return cached;
        if (documents.Count >= MaximumDocuments)
            throw new DefinitionResolutionException("RES_LIMIT", "Resolution is limited to 64 local source documents per operation.");
        var pending = ReadLocalAsync(path);
        documents.Add(path, pending);
        return pending;
    }

    private async Task<DefinitionDocument> ReadLocalAsync(string path)
    {
        try
        {
            EnsureLocalFile(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = stream.Length;
            if (length > MaximumDocumentBytes)
                throw new DefinitionResolutionException("RES_LIMIT", "A local definition or source contract exceeds the 4 MiB limit.");
            if (totalBytes + length > MaximumTotalBytes)
                throw new DefinitionResolutionException("RES_LIMIT", "Resolution exceeds the 16 MiB total source limit.");
            totalBytes += (int)length;
            var buffer = new byte[(int)length + 1];
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken).ConfigureAwait(false);
            if (read != length)
                throw new DefinitionResolutionException("RES_READ", "The local file changed during resolution. Retry after it stops changing.");
            using var reader = new StreamReader(new MemoryStream(buffer, 0, read));
            var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            var parsed = DescriptorSyntaxValidation.Validate(text, cancellationToken);
            return parsed.Valid && parsed.Syntax is { } syntax ? new(path, syntax)
                : throw new DefinitionResolutionException("RES_PARSE", "The local file must contain one bounded YAML or JSON mapping with unique keys.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new DefinitionResolutionException("RES_READ", "The local file does not exist. Check the path relative to the referencing document.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new DefinitionResolutionException("RES_READ", "The local file could not be opened. Check its path and read permissions.");
        }
    }

    private static void EnsureLocalFile(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            throw new DefinitionResolutionException("RES_UNSUPPORTED", "Network shares and device paths are unsupported.");
        var root = Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() && new DriveInfo(root).DriveType == DriveType.Network)
            throw new DefinitionResolutionException("RES_UNSUPPORTED", "Network drives are unsupported.");

        // Check the path from its root before opening any linked directory or file.
        var current = root;
        foreach (var segment in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0 && !IsMacOsDirectoryAlias(current))
                throw new DefinitionResolutionException("RES_UNSUPPORTED", "Symbolic links and junctions are unsupported for local definition resolution.");
        }
    }

    // macOS exposes these local system directories through aliases into /private.
    private static bool IsMacOsDirectoryAlias(string path)
    {
        if (!OperatingSystem.IsMacOS() || Path.GetDirectoryName(path) != "/") return false;
        var name = Path.GetFileName(path);
        if (name is not ("etc" or "tmp" or "var")) return false;
        var target = Path.Combine("/private", name);
        return new DirectoryInfo(path).ResolveLinkTarget(returnFinalTarget: false)?.FullName == target
            && IsOrdinaryDirectory("/private") && IsOrdinaryDirectory(target);
    }

    private static bool IsOrdinaryDirectory(string path)
        => (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    internal static string? Text(YamlMappingNode node, string key) => (ContractDocument.Child(node, key) as YamlScalarNode)?.Value;
}
