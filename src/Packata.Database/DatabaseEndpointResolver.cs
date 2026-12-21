using System.Net;
using System.Web;
using Packata.Core.Contracts;

namespace Packata.Database;

/// <summary>Deterministic URL adaptation; never includes inputs in diagnostic messages.</summary>
public static class DatabaseEndpointResolver
{
    public static string BuildConnectionUrl(ConnectionLocation location, DatabaseRuntimeOptions? runtime = null)
    {
        ArgumentNullException.ThrowIfNull(location);
        var url = string.IsNullOrWhiteSpace(location.ConnectionUrl) ? BuildStructuredUrl(location) : location.ConnectionUrl;
        var uri = ParseConnectionUrl(url);
        var options = ParseOptions(uri);
        if (runtime?.Options is null) return url;
        ApplyRuntimeOptions(options, runtime);
        return RenderUrl(url, options);
    }

    private static Uri ParseConnectionUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !url.Contains("://", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("A valid database connection URL without a fragment is required.", "location");

        ValidateEncoding(url);
        return uri;
    }

    private static string BuildStructuredUrl(ConnectionLocation location)
    {
        if (string.IsNullOrWhiteSpace(location.Scheme) || !Uri.CheckSchemeName(location.Scheme))
            throw new ArgumentException("A valid database connection scheme is required.", nameof(location));
        if (string.IsNullOrWhiteSpace(location.Host) && string.IsNullOrWhiteSpace(location.Database))
            throw new ArgumentException("A database connection requires a host or database.", nameof(location));
        if (location.Port is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(location), "The database connection port is invalid.");
        var host = NormalizeHost(location.Host);
        var port = location.Port is null ? "" : $":{location.Port}";
        var database = string.IsNullOrEmpty(location.Database) ? "" : $"/{Uri.EscapeDataString(location.Database)}";
        return $"{location.Scheme}://{host}{port}{database}";
    }

    private static string NormalizeHost(string? value)
    {
        var host = string.IsNullOrWhiteSpace(value) ? "." : value.Trim();
        if (IPAddress.TryParse(host.Trim('[', ']'), out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return $"[{address}]";
        if (host != "." && Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new ArgumentException("A valid database host is required.", "location");
        return host;
    }

    private static Dictionary<string, string> ParseOptions(Uri uri)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (!options.TryAdd(HttpUtility.UrlDecode(pair[0]), pair.Length == 2 ? HttpUtility.UrlDecode(pair[1]) : ""))
                throw new ArgumentException("The connection URL contains duplicate provider options.", "location");
        }
        return options;
    }

    private static void ApplyRuntimeOptions(Dictionary<string, string> options, DatabaseRuntimeOptions runtime)
    {
        var runtimeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in runtime.Options ?? new Dictionary<string, string>())
        {
            if (!runtimeKeys.Add(pair.Key))
                throw new ArgumentException("Runtime configuration contains duplicate provider options.", nameof(runtime));
            options[pair.Key] = pair.Value;
        }
    }

    private static string RenderUrl(string url, Dictionary<string, string> options)
    {
        // Preserve the original authority, including explicitly empty username/password components.
        var query = options.Count == 0 ? "" : "?" + string.Join('&', options.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));
        var index = url.IndexOf('?');
        return (index < 0 ? url : url[..index]) + query;
    }

    private static void ValidateEncoding(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '%' && (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2])))
                throw new ArgumentException("The connection URL contains invalid percent encoding.");
        }
    }
}
