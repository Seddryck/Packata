using System.Data.Common;
using System.Text.RegularExpressions;
using Packata.Core.Contracts;

namespace Packata.OpenLineage;

internal static class PublicMetadata
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Assignment = new(
        """(?<key>[\w.\[\]-]+(?:[ +_-](?:id|key|token|password|signature|string|url))?)["']?\s*[:=]""", Options);
    private static readonly Regex Authorization = new(
        @"\b(?:bearer|basic)[+\s]+\S|[?&#]code=|//[^/?#\s]*@|(?:^|\s)[^\s/:]+:[^\s/]+@", Options);

    public static bool IsProducer(Uri uri) =>
        uri is { IsAbsoluteUri: true } && uri.IsWellFormedOriginalString() && IsIdentifier(uri.OriginalString)
        && !ContainsCredentials(uri.AbsoluteUri);

    public static bool IsIdentifier(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || ContainsCredentials(value))
            return false;

        if (!value.Contains(":/", StringComparison.Ordinal) && !value.StartsWith("//", StringComparison.Ordinal))
            return !value.Contains(@":\", StringComparison.Ordinal);

        // Validate the supplied public identity, never derive one by removing provider options.
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString()
            && uri.UserInfo.Length == 0 && (uri.Host.Length > 0 || uri.IsFile)
            && !HasSensitiveQuery(uri.Query);
    }

    private static bool HasSensitiveQuery(string query)
    {
        foreach (var parameter in query.TrimStart('?').Split('&', ';'))
        {
            var separator = parameter.IndexOf('=');
            if (separator <= 0) continue;
            var key = Uri.UnescapeDataString(parameter[..separator]);
            if (IsSensitiveKey(key)) return true;
        }

        return false;
    }

    private static bool IsSensitiveKey(string key)
    {
        var normalized = string.Concat(key.Where(char.IsLetterOrDigit)).ToLowerInvariant();
        return SensitiveMetadata.IsSensitiveProperty(normalized)
            || normalized is "user" or "userid" or "authorization" or "proxyauthorization" or "auth"
                or "sig" or "key" or "accountkey" or "privatekey" or "sharedaccesssignature"
                or "passphrase" or "sas" or "cookie" or "pass" or "passwd"
            || normalized.EndsWith("signature", StringComparison.Ordinal);
    }

    private static bool IsConnectionString(string text)
    {
        var separator = text.IndexOf('=');
        if (separator < 1 || !text.Contains(';') || text.AsSpan(0, separator).ContainsAny('/', '?')) return false;
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = text };
            return builder.Count > 1 || builder.Keys.Cast<string>().Any(IsSensitiveKey);
        }
        catch (ArgumentException)
        {
            // A malformed connection string can still contain readable credentials.
            return true;
        }
    }

    public static string Description(string value) => ContainsCredentials(value) ? "[redacted]" : value;

    private static bool ContainsCredentials(string text)
    {
        // Inspect nested URL values too. Keep the original spelling for safe metadata.
        for (var depth = 0; depth < 4; depth++)
        {
            if (Authorization.IsMatch(text) || IsConnectionString(text)) return true;
            foreach (Match match in Assignment.Matches(text))
                if (IsSensitiveKey(match.Groups["key"].Value)) return true;

            var decoded = Uri.UnescapeDataString(text);
            if (decoded == text) return false;
            text = decoded;
        }

        return true;
    }
}
