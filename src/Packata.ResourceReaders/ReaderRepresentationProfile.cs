using Packata.Core.Contracts;

namespace Packata.ResourceReaders;

internal sealed record ReaderRepresentationProfile(string Name, Func<DataField, Type?> SelectType, Action<DataField, object>? ValidateValue = null,
    Func<DataField, byte[], object>? ConvertBinary = null)
{
    internal static (ReaderRepresentationProfile Profile, Type Type)? Resolve(
        IReadOnlyList<ReaderRepresentationProfile> profiles, DataField field)
    {
        (ReaderRepresentationProfile Profile, Type Type)? selected = null;
        foreach (var profile in profiles)
        {
            if (profile.SelectType(field) is not { } type) continue;
            if (selected is { } previous)
            {
                throw new InvalidOperationException(
                    $"Reader representation profiles '{previous.Profile.Name}' and '{profile.Name}' both select a type for field '{field.Name}'.");
            }
            selected = (profile, type);
        }

        return selected;
    }
}
