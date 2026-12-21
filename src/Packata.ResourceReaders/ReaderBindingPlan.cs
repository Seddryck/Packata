using System.Collections.ObjectModel;
using System.Data;
using Packata.Core;
using Packata.Core.Contracts;

namespace Packata.ResourceReaders;

internal sealed class ReaderBindingPlan(IDataEndpointReaderProvider reader)
{
    private readonly Dictionary<int, ResolvedField> _fields = [];
    private readonly List<ReaderRepresentationRequest> _binaryFields = [];
    internal IReadOnlyDictionary<int, ReaderFieldBinding> NativeBindings =>
        _fields.Count == 0 ? ReadOnlyDictionary<int, ReaderFieldBinding>.Empty
            : new ReadOnlyDictionary<int, ReaderFieldBinding>(_fields.ToDictionary(entry => entry.Key, entry => entry.Value.Binding));

    internal bool HasBindings => _fields.Count > 0;
    internal bool RequiresBindings => HasBindings || _binaryFields.Count > 0;

    internal string? GetUnconvertedText(IDataRecord row, int ordinal)
        => reader.GetUnconvertedText(row, ordinal);

    internal bool TryGetField(int ordinal, out ResolvedField? field) => _fields.TryGetValue(ordinal, out field);

    internal static ReaderBindingPlan Create(IDataEndpointReaderProvider reader, DataSchema? schema,
        IReadOnlyList<ReaderRepresentationProfile> profiles, IReadOnlyList<ReaderValueConverter> converters,
        ReaderBindingCatalog catalog)
    {
        var plan = new ReaderBindingPlan(reader);
        if (schema is null) return plan;

        var providers = new Lazy<IReadOnlyList<IReaderBindingProvider>>(() =>
        {
            var discovered = catalog.Load(reader.BindingKey, profiles);
            return reader is IReaderBindingProvider native ? [native, .. discovered] : discovered;
        });
        for (var ordinal = 0; ordinal < schema.Fields.Count; ordinal++)
        {
            if (CreateRequest(reader, schema, schema.Fields[ordinal], profiles, converters) is not { } request)
                continue;
            var binding = Resolve(reader.BindingKey, request, converters, candidate =>
                FindNative(reader.BindingKey, candidate, providers.Value));
            if (binding is not null) plan._fields.Add(ordinal, binding);
            else if (request.IsWkb) plan._binaryFields.Add(request);
            else throw NoBinding(reader.BindingKey, request);
        }

        return plan;
    }

    internal void BindBinaryFields(IDataRecord row, IReadOnlyList<ReaderValueConverter> converters)
    {
        foreach (var request in _binaryFields)
        {
            var ordinal = row.GetOrdinal(request.Field.PhysicalName ?? request.Field.Name);
            var physicalType = row.GetFieldType(ordinal);
            var binding = Resolve(reader.BindingKey, request, converters,
                candidate => FindBinary(candidate.RuntimeType, physicalType))
                ?? throw NoBinding(reader.BindingKey, request);
            _fields.Add(ordinal, binding);
        }
    }

    private static ReaderFieldBinding? FindBinary(Type target, Type physicalType)
        => target == typeof(byte[]) && (physicalType == typeof(byte[]) || physicalType == typeof(ReadOnlyMemory<byte>))
            ? new(typeof(byte[])) : null;

    private static ReaderRepresentationRequest? CreateRequest(IDataEndpointReaderProvider reader, DataSchema schema,
        DataField field, IReadOnlyList<ReaderRepresentationProfile> profiles, IReadOnlyList<ReaderValueConverter> converters)
    {
        var selection = ReaderRepresentationProfile.Resolve(profiles, field);
        var target = selection?.Type ?? reader.GetDefaultRepresentation(field);
        if (target is null && field.Spatial?.Encoding is SpatialEncoding.Wkb or SpatialEncoding.Ewkb)
            target = typeof(byte[]);
        if (target is not null)
        {
            return new(field, target, selection?.Profile.Name, ReaderMissingValues.Resolve(schema, field))
            {
                ValidateValue = selection?.Profile.ValidateValue,
                ConvertBinary = selection?.Profile.ConvertBinary
            };
        }

        if (converters.Count == 0 || FieldTypeResolver.Resolve(field, TypeMappingOptions.Strict).RuntimeType is not { } defaultType)
            return null;

        var request = new ReaderRepresentationRequest(field, defaultType, null, ReaderMissingValues.Resolve(schema, field));
        return converters.Any(converter => converter.Matches(request)) ? request : null;
    }

    private static ResolvedField? Resolve(string key, ReaderRepresentationRequest request,
        IReadOnlyList<ReaderValueConverter> converters, Func<ReaderRepresentationRequest, ReaderFieldBinding?> findNative)
    {
        if (findNative(request) is { } native) return new(request, native, null);
        return ResolveConverter(key, request, converters, findNative) ?? ResolveBinaryConverter(request, findNative);
    }

    private static ResolvedField? ResolveConverter(string key, ReaderRepresentationRequest request,
        IReadOnlyList<ReaderValueConverter> converters, Func<ReaderRepresentationRequest, ReaderFieldBinding?> findNative)
    {
        ResolvedField? result = null;
        foreach (var converter in converters.Where(candidate => candidate.Matches(request)))
        {
            var sourceRequest = request with { RuntimeType = converter.SourceType };
            if (findNative(sourceRequest) is not { } source) continue;

            if (!RepresentationType.Same(converter.OutputType, request.RuntimeType))
            {
                throw new InvalidOperationException(
                    $"Converter for {Describe(key, request)} declares output '{converter.OutputType.FullName}'.");
            }
            if (result is not null)
                throw new InvalidOperationException($"Multiple fallback converters can bind {Describe(key, request)}.");

            result = new(request, source, converter);
        }

        return result;
    }

    private static ResolvedField? ResolveBinaryConverter(ReaderRepresentationRequest request,
        Func<ReaderRepresentationRequest, ReaderFieldBinding?> findNative)
    {
        if (!request.IsWkb || request.ConvertBinary is not { } convert
            || findNative(request with { RuntimeType = typeof(byte[]) }) is not { } source)
            return null;

        var converter = new ReaderValueConverter(typeof(byte[]), request.RuntimeType, request.RuntimeType,
            value => convert(request.Field, (byte[])value), null, null, request.Encoding);
        return new(request, source, converter);
    }

    private static NotSupportedException NoBinding(string key, ReaderRepresentationRequest request) =>
        new($"No binding for {Describe(key, request)}. Install a reader integration or configure a converter from a type supported by this reader.");

    private static ReaderFieldBinding? FindNative(string key, ReaderRepresentationRequest request,
        IReadOnlyList<IReaderBindingProvider> providers)
    {
        ReaderFieldBinding? result = null;
        foreach (var provider in providers)
        {
            ReaderFieldBinding? binding;
            try
            {
                binding = provider.TryBind(request);
            }
            catch (Exception error) when (error is IOException or TypeLoadException or TypeInitializationException)
            {
                throw new InvalidOperationException(
                    $"Cannot use binding '{provider.GetType().FullName}' for {Describe(key, request)}. Check its installed dependencies.",
                    error);
            }

            if (binding is null) continue;
            if (!RepresentationType.Same(binding.RuntimeType, request.RuntimeType))
            {
                throw new InvalidOperationException(
                    $"Binding '{provider.GetType().FullName}' for {Describe(key, request)} declares '{binding.RuntimeType.FullName}'.");
            }
            if (result is not null)
                throw new InvalidOperationException($"Multiple native bindings match {Describe(key, request)}.");

            result = binding;
        }

        return result;
    }

    private static string Describe(string key, ReaderRepresentationRequest request) =>
        $"reader '{key}', field '{request.Field.Name}' as '{request.RuntimeType.FullName}'"
        + (request.ProfileName is { } profile ? $" from '{profile}'" : string.Empty);

    internal sealed record ResolvedField(ReaderRepresentationRequest Request, ReaderFieldBinding Binding, ReaderValueConverter? Converter);
}
