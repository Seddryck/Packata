namespace Packata.Application.Resolution;

/// <summary>Original spelling and dialect-specific components of a document reference.</summary>
internal sealed record DocumentReference(string Original, string Dialect, string Locator, string? Version, string? Fragment)
{
    internal static DocumentReference ParseVersioned(string reference, string dialect)
    {
        var hash = reference.IndexOf('#');
        var locator = hash < 0 ? reference : reference[..hash];
        var fragment = hash < 0 ? null : reference[(hash + 1)..];
        var at = locator.LastIndexOf('@');
        var authority = locator.IndexOf("://", StringComparison.Ordinal);
        var pathStart = authority < 0 ? 0 : locator.IndexOf('/', authority + 3);
        var hasVersion = at >= 0 && pathStart >= 0 && at > locator.LastIndexOf('/') && at >= pathStart;
        return new(reference, dialect, hasVersion ? locator[..at] : locator,
            hasVersion ? locator[(at + 1)..] : null, fragment);
    }
}

/// <summary>Per-use grammar and document identity rules, independent of source retrieval.</summary>
internal interface IDocumentReferenceDialect<TTarget>
{
    DocumentReference Parse(string reference);
    void AssertVersion(DefinitionDocument document, DocumentReference reference);
    TTarget Select(DefinitionDocument document, DocumentReference reference);
}

/// <summary>Explicit retrieval pipeline. Additional locator schemes require an injected resolver.</summary>
internal sealed class DocumentReferenceResolver(
    Func<string, Task<DefinitionDocument>> retrieve,
    Func<DocumentReference, string, string>? locate = null)
{
    internal async Task<(DefinitionDocument Document, TTarget Target)> ResolveAsync<TTarget>(
        string reference, string referencingFile, IDocumentReferenceDialect<TTarget> dialect, ISet<TTarget>? active = null)
    {
        var parsed = dialect.Parse(reference);
        var path = (locate ?? ResolveLocal)(parsed, referencingFile);
        var document = await retrieve(path).ConfigureAwait(false);
        dialect.AssertVersion(document, parsed);
        var target = dialect.Select(document, parsed);
        if (active is not null && !active.Add(target))
            throw new DefinitionResolutionException("RES_CYCLE", "The reference chain refers back to a target already being resolved.");
        return (document, target);
    }

    internal static string ResolveLocal(DocumentReference reference, string referencingFile)
    {
        if (reference.Locator.Length == 0) return referencingFile;
        return ResolveRelativeFile(reference.Locator, Path.GetDirectoryName(referencingFile)!);
    }

    internal static string ResolveRelativeFile(string locator, string baseDirectory)
    {
        if (Path.IsPathRooted(locator) || locator.IndexOfAny(['\\', ':', '?', '#', '*', '"', '<', '>', '|']) >= 0)
            throw new DefinitionResolutionException("RES_UNSUPPORTED", "Only relative local file locators are supported.");
        if (Path.GetExtension(locator).ToLowerInvariant() is not (".yaml" or ".yml" or ".json"))
            throw new DefinitionResolutionException("RES_UNSUPPORTED", "Registry identifiers require an explicit locator resolver.");
        try { return Path.GetFullPath(locator, baseDirectory); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new DefinitionResolutionException("RES_LOCATOR", "The relative document file path is invalid.");
        }
    }
}

