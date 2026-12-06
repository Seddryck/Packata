using PocketCsvReader;

namespace Packata.ResourceReaders;

internal sealed record LocalFileGlob(string DeclaredPath, string Root, string Pattern)
{
    private static readonly char[] Wildcards = ['*', '?'];
    private static readonly char[] Separators = ['/', '\\'];

    public static LocalFileGlob? Parse(string declaredPath, string baseDirectory)
    {
        if (declaredPath.IndexOfAny(Wildcards) < 0)
            return null;

        if (!Path.IsPathRooted(declaredPath) && Uri.TryCreate(declaredPath, UriKind.Absolute, out var uri))
            return uri.IsFile ? ParseFileUri(declaredPath, uri) : null;

        var patternStart = PatternStart(declaredPath, declaredPath.IndexOfAny(Wildcards));
        var prefix = declaredPath[..patternStart].Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        var root = prefix.Length == 0 ? baseDirectory : Path.GetFullPath(prefix, baseDirectory);
        return new(declaredPath, root, declaredPath[patternStart..]);
    }

    private static LocalFileGlob? ParseFileUri(string declaredPath, Uri uri)
    {
        var path = uri.AbsolutePath;
        var firstWildcard = path.IndexOfAny(Wildcards);
        if (firstWildcard < 0)
            return null;

        var patternStart = PatternStart(path, firstWildcard);
        var root = new UriBuilder(uri) { Path = path[..patternStart], Query = "", Fragment = "" }.Uri.LocalPath;
        var pattern = path[patternStart..];
        var decoded = Uri.UnescapeDataString(pattern);
        if (pattern.Contains("%2a", StringComparison.OrdinalIgnoreCase) || pattern.Contains("%3f", StringComparison.OrdinalIgnoreCase))
            throw new LocalFileGlobException($"File URI glob '{declaredPath}' contains an encoded wildcard in the pattern. Use a literal file URI or a local glob without encoded wildcards.");
        return new(declaredPath, root, decoded);
    }

    private static int PatternStart(string path, int firstWildcard) =>
        path.LastIndexOfAny(Separators, firstWildcard) + 1;

    public IReadOnlyList<Func<Stream>> Expand(string endpointId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Func<Stream>[] matches;
        try
        {
            matches = From.Glob(Root, Pattern).ToArray();
        }
        catch (DirectoryNotFoundException)
        {
            matches = [];
        }
        catch (ArgumentException error)
        {
            throw new LocalFileGlobException($"Invalid local file glob '{DeclaredPath}' for endpoint '{endpointId}'. {error.Message}", error);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (matches.Length == 0)
            throw new LocalFileGlobException($"Local file glob '{DeclaredPath}' for endpoint '{endpointId}' matched no files. Check the directory and case-sensitive pattern.");
        return matches;
    }
}

internal sealed class LocalFileGlobException(string message, Exception? inner = null) : IOException(message, inner);
