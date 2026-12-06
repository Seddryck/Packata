using Packata.Core.Contracts;

namespace Packata.ResourceReaders;

internal static class WkbTextTransport
{
    internal static Func<string, byte[]>? FindDecoder(string? transport) => transport?.Trim().ToLowerInvariant() switch
    {
        "hex" => text => Convert.FromHexString(text.Trim()),
        "base64" => Convert.FromBase64String,
        _ => null
    };

    internal static Func<string, byte[]> Bind(DataField field)
    {
        var transport = field.Spatial?.TextTransport;
        if (FindDecoder(transport) is not { } decode)
        {
            throw new NotSupportedException(
                $"Cannot bind delimited WKB field '{field.Name}' with text transport '{transport ?? "unspecified"}'. Declare hex or base64.");
        }

        return text =>
        {
            try
            {
                return decode(text);
            }
            catch (FormatException error)
            {
                throw new FormatException($"Spatial field '{field.Name}' contains invalid {transport} WKB text.", error);
            }
        };
    }
}
