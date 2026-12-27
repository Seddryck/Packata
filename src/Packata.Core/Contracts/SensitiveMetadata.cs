using System.Text.RegularExpressions;

namespace Packata.Core.Contracts;

internal static class SensitiveMetadata
{
    public static bool IsSensitiveProperty(string name) => Regex.IsMatch(name,
        "(?i)password|pwd|secret|token|credential|connectionUrl|connectionString|api.?key|access.?key|^username$|^uid$", RegexOptions.None, TimeSpan.FromSeconds(1));
}
