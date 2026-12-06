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

        var path = declaredPath;
        Uri? fileUri = null;
        if (!Path.IsPathRooted(path) && Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile)
                return null;
            fileUri = uri;
            path = uri.AbsolutePath;
        }

        var firstWildcard = path.IndexOfAny(Wildcards);
        if (firstWildcard < 0)
            return null;

        var patternStart = path.LastIndexOfAny(Separators, firstWildcard) + 1;
        var prefix = path[..patternStart];
        var pattern = path[patternStart..];
        if (fileUri is not null)
        {
            prefix = new UriBuilder(fileUri) { Path = prefix, Query = "", Fragment = "" }.Uri.LocalPath;
            // Decode URI escapes only after finding the authored wildcard and its directory.
            var decoded = Uri.UnescapeDataString(pattern);
            if (decoded.Count(character => character is '*' or '?') != pattern.Count(character => character is '*' or '?'))
                throw new LocalFileGlobException($"File URI glob '{declaredPath}' contains an encoded wildcard in the pattern. Use a literal file URI or a local glob without encoded wildcards.");
            pattern = decoded;
        }

        var root = prefix.Length == 0 ? baseDirectory : Path.GetFullPath(
            prefix.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar), baseDirectory);
        return new(declaredPath, root, pattern);
    }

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
