namespace Packata.Application.Resolution;

internal sealed class DefinitionResolutionException(string code, string message) : InvalidOperationException(message)
{
    internal string Code { get; } = code;
}

/// <summary>Parses the local file subset of the RFC-0032 Option C locator grammar without opening a source.</summary>
internal sealed record DefinitionLocator(string File, string? Version, string? Fragment, IReadOnlyList<string> Segments)
{
    internal const string LinkType = "semanticDefinition";

    internal static DefinitionLocator Parse(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 4096 || reference.Any(char.IsControl))
            throw Malformed("A semanticDefinition link requires a non-empty locator of at most 4096 characters.");

        var separator = reference.IndexOf('#');
        var locator = separator < 0 ? reference : reference[..separator];
        var fragment = separator < 0 ? null : reference[(separator + 1)..];
        if (locator.Length == 0) throw Malformed("Supply a definition file before the fragment.");
        var segments = FragmentSegments(fragment);
        var versionSeparator = locator.LastIndexOf('@');
        var hasVersion = versionSeparator > locator.LastIndexOf('/');
        var version = hasVersion ? locator[(versionSeparator + 1)..] : null;
        var path = hasVersion ? locator[..versionSeparator] : locator;
        ValidateVersion(version);
        if (path.Contains("://", StringComparison.Ordinal))
            throw Unsupported("Network and file URI locators are unsupported. Use a relative local definition file.");

        var file = Unescape(path);
        if (file.Length == 0 || file[0] == '/' || file.IndexOfAny(['\\', ':', '?', '#', '*', '"', '<', '>', '|']) >= 0)
            throw Unsupported("Only relative local YAML or JSON file locators are supported.");
        if (Path.GetExtension(file).ToLowerInvariant() is not (".yaml" or ".yml" or ".json"))
            throw Unsupported("Registry identifiers are unsupported. Reference a relative .yaml, .yml or .json file.");
        return new(file, version, fragment, segments);
    }

    private static void ValidateVersion(string? version)
    {
        if (version is null) return;
        var pin = WithoutPrefix(version);
        if (pin.Length == 0 || !char.IsAsciiLetterOrDigit(pin[0])
            || pin.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '+' or '-')))
            throw Malformed("Use an exact @version or @latest. Version ranges are unsupported.");
    }

    internal static string[] FragmentSegments(string? fragment)
    {
        if (fragment is null) return [];
        if (!fragment.StartsWith('/') || fragment.Contains('#'))
            throw Malformed("A fragment must start with '/' and identify a property.");
        var decoded = Unescape(fragment);
        var segments = decoded[1..].Split('/');
        if (segments.Length > 64 || segments.Any(segment => segment.Length == 0 || HasInvalidPointerEscape(segment)))
            throw Malformed("A fragment requires non-empty path segments with valid JSON Pointer escapes.");
        return segments.Select(segment => segment.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)).ToArray();
    }

    private static bool HasInvalidPointerEscape(string segment)
    {
        for (var index = 0; index < segment.Length; index++)
            if (segment[index] == '~' && (++index == segment.Length || segment[index] is not ('0' or '1'))) return true;
        return false;
    }

    private static string Unescape(string text)
    {
        for (var index = text.IndexOf('%'); index >= 0; index = text.IndexOf('%', index + 3))
        {
            if (index + 2 >= text.Length || !Uri.IsHexDigit(text[index + 1]) || !Uri.IsHexDigit(text[index + 2]))
                throw Malformed("Use valid percent escapes in the definition locator.");
        }
        var result = Uri.UnescapeDataString(text);
        if (result.Any(char.IsControl)) throw Malformed("A definition locator cannot contain control characters.");
        return result;
    }

    internal static string WithoutPrefix(string version) => version.StartsWith('v') ? version[1..] : version;

    internal string TargetPath(string referencingFile)
    {
        try { return Path.GetFullPath(File, Path.GetDirectoryName(referencingFile)!); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw Malformed("The relative definition file path is invalid.");
        }
    }

    internal string Rebase(string referencingFile, string outputFile)
    {
        var relative = Path.GetRelativePath(Path.GetDirectoryName(outputFile)!, TargetPath(referencingFile));
        if (Path.IsPathRooted(relative))
            throw new DefinitionResolutionException("RES_OUTPUT_BASE", "The output directory cannot preserve the relative definition link. Write the result on the same volume.");
        var escaped = string.Join("/", relative.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));
        return escaped + (Version is null ? "" : "@" + Version) + (Fragment is null ? "" : "#" + Fragment);
    }

    private static DefinitionResolutionException Malformed(string message) => new("RES_LOCATOR", message);
    private static DefinitionResolutionException Unsupported(string message) => new("RES_UNSUPPORTED", message);
}
