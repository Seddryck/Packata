using Packata.Core.Contracts;

namespace Packata.Application;

internal sealed record DirectInferenceBinding(
    string? Path = null,
    DataFormat? Format = null,
    ConnectionLocation? Connection = null,
    string? DatabaseObject = null,
    AssetKind DatabaseObjectKind = AssetKind.Unknown)
{
    internal static DirectInferenceBinding ForFile(Uri source, DataEndpoint endpoint, string target,
        string format, ICollection<string> warnings)
    {
        var path = source.AbsoluteUri;
        if (source.IsFile && format == "datapackage")
        {
            path = new Uri(target).MakeRelativeUri(source).OriginalString;
            if (path.Length == 0 || path.StartsWith('.') || path.StartsWith('~') || Uri.IsWellFormedUriString(path, UriKind.Absolute))
            {
                warnings.Add("Data Package requires a relative resource path within the output directory. The descriptor contains the schema only.");
                return new();
            }
        }
        else if (!source.IsFile)
        {
            path = WithoutCredentials(source);
            if (path != source.AbsoluteUri)
                warnings.Add("The generated file binding omits URL credentials, query parameters, and fragments.");
        }
        return new(Path: path, Format: endpoint.Format);
    }

    internal static DirectInferenceBinding ForDatabase(DataAsset asset, DataEndpoint endpoint, string target,
        ICollection<string> warnings)
    {
        var location = (ConnectionLocation)endpoint.Location;
        var source = new Uri(location.ConnectionUrl ?? throw new InvalidOperationException("Database inference returned no connection URL."));
        // The inference provider has removed user information. Preserve DubUrl path syntax when dropping options.
        var url = source.OriginalString.Split(['?', '#'], 2)[0];
        if (source.Scheme is ("sqlite" or "sq" or "duckdb" or "duck") && source.Host is ("." or "localhost"))
        {
            var file = System.IO.Path.GetFullPath(Uri.UnescapeDataString(source.AbsolutePath.TrimStart('/')));
            var relative = new Uri(target).MakeRelativeUri(new Uri(file));
            // DubUrl uses an empty authority and two leading path slashes for absolute file paths.
            url = relative.IsAbsoluteUri || relative.OriginalString.StartsWith("../", StringComparison.Ordinal)
                ? $"{source.Scheme}:////{new Uri(file).AbsolutePath.TrimStart('/')}"
                : $"{source.Scheme}://./{relative.OriginalString}";
        }
        if (source.Query.Length > 0 || source.Fragment.Length > 0)
            warnings.Add("The generated database binding omits URL credentials and provider options. Use --connection-env to supply runtime settings.");
        return new(Connection: location with { ConnectionUrl = url },
            DatabaseObject: asset.PhysicalName, DatabaseObjectKind: asset.Kind);
    }

    private static string WithoutCredentials(Uri source) =>
        new UriBuilder(source) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.AbsoluteUri;
}
