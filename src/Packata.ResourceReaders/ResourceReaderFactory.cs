using System.Data;
using Packata.Core.Contracts;
using Packata.Core.Reading;
using Packata.ResourceReaders.Providers;

namespace Packata.ResourceReaders;

/// <summary>
/// Concurrent-safe reader entry point for canonical endpoints. A returned reader owns the streams,
/// commands, and connections opened for it and releases them when disposed.
/// Inline endpoints accept enumerable rows represented by string-keyed dictionaries, or positional
/// enumerable rows when a schema supplies the column names.
/// </summary>
public sealed class ResourceReaderFactory : IDataEndpointReaderFactory, IDataEndpointReadCapabilities
{
    private readonly IEndpointStreamResolver _streams;
    private readonly string? _localGlobBaseDirectory;
    private readonly IReadOnlyList<IDataEndpointReaderProvider> _providers;
    private readonly DataFormatResolver _formats;
    private readonly CategoryDecodingOptions _categories;
    private readonly IReadOnlyList<ReaderRepresentationProfile> _representationProfiles;
    private readonly IReadOnlyList<ReaderValueConverter> _valueConverters;
    private readonly ReaderBindingCatalog _bindingCatalog = ReaderBindingCatalog.ForApplication();

    public ResourceReaderFactory(IEndpointStreamResolver? streams = null)
        : this(streams, DefaultProviders(), new DataFormatResolutionOptions())
    { }

    /// <summary>Creates a factory with explicitly registered providers evaluated before the built-in readers.</summary>
    public static ResourceReaderFactory Create(Action<ResourceReaderFactoryOptions> configure,
        IEndpointStreamResolver? streams = null)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new ResourceReaderFactoryOptions();
        configure(options);
        return new ResourceReaderFactory(streams,
            options.CombineWith(DefaultProviders()), options.Formats, CategoryDecodingOptions.From(options),
            options.GetRepresentationProfiles(), options.GetValueConverters(), options.LocalGlobBaseDirectory);
    }

    internal ResourceReaderFactory(IEndpointStreamResolver? streams,
        IEnumerable<IDataEndpointReaderProvider> providers)
        : this(streams, providers, new DataFormatResolutionOptions())
    { }

    private ResourceReaderFactory(IEndpointStreamResolver? streams,
        IEnumerable<IDataEndpointReaderProvider> providers,
        DataFormatResolutionOptions formatOptions, CategoryDecodingOptions? categories = null,
        IReadOnlyList<ReaderRepresentationProfile>? representationProfiles = null,
        IReadOnlyList<ReaderValueConverter>? valueConverters = null, string? localGlobBaseDirectory = null)
    {
        _streams = streams ?? new DefaultEndpointStreamResolver();
        _localGlobBaseDirectory = localGlobBaseDirectory;
        _providers = providers.ToArray();
        _categories = categories ?? new();
        _representationProfiles = representationProfiles ?? [];
        _valueConverters = valueConverters ?? [];
        foreach (var provider in _providers.OfType<DelimitedReaderProvider>())
            provider.DecodeCategories = _categories.Enabled;
        _formats = new DataFormatResolver(formatOptions);
    }

    public ValueTask<T?> GetCapabilityAsync<T>(DataEndpointReadRequest request, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (_categories.Enabled || !request.IsOrdinaryRead())
            return ValueTask.FromResult<T?>(null);

        var format = _formats.Resolve(request.Endpoint);
        var provider = _providers.FirstOrDefault(candidate => candidate.CanHandle(request, format));
        if (provider is not IDataEndpointReadCapabilities capabilities || Bind(provider, request.Schema).RequiresBindings)
            return ValueTask.FromResult<T?>(null);
        return capabilities.GetCapabilityAsync<T>(request, cancellationToken);
    }
    internal bool CanRead(DataEndpointReadRequest request)
    {
        var format = _formats.Resolve(request.Endpoint);
        var provider = _providers.FirstOrDefault(candidate => candidate.CanHandle(request, format));
        return provider is not null && (request.DerivedCsv is null || provider is DelimitedReaderProvider);
    }

    public async ValueTask<IDataReader> OpenAsync(DataEndpoint endpoint, DataSchema? schema = null,
        CancellationToken cancellationToken = default)
        => await OpenAsync(new DataEndpointReadRequest(endpoint, schema), cancellationToken).ConfigureAwait(false);

    public async ValueTask<IDataReader> OpenAsync(DataEndpointReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var endpoint = request.Endpoint;
        ArgumentNullException.ThrowIfNull(endpoint);
        cancellationToken.ThrowIfCancellationRequested();

        var format = _formats.Resolve(endpoint);
        var provider = _providers.FirstOrDefault(candidate => candidate.CanHandle(request, format));
        ValidateProjectionRead(request, provider);
        if (request.TimestampWindow is not null) ValidateTimestampWindow(request, provider);
        if (request.Scope is not null) return await OpenScopedAsync(request, provider, format, cancellationToken).ConfigureAwait(false);

        if (request.IndexedRead is { } indexed)
            return await OpenIndexedAsync(request, indexed, provider, format, cancellationToken).ConfigureAwait(false);

        return await OpenOrdinaryAsync(request, provider, format, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<IDataReader> OpenScopedAsync(DataEndpointReadRequest request,
        IDataEndpointReaderProvider? provider, ResolvedDataFormat format, CancellationToken cancellationToken)
    {
        if (request.IndexedRead is not null || request.TimestampWindow is not null)
            throw new NotSupportedException("An execution scope cannot be combined with indexed or timestamp window reads.");
        if (provider?.SupportsRuleScope == true)
            return await OpenOrdinaryAsync(request, provider, format, cancellationToken).ConfigureAwait(false);
        if (request.Endpoint.Location is not (PathLocation or InlineLocation))
            throw new NotSupportedException("The selected endpoint does not support execution scopes.");

        var reader = await OpenOrdinaryAsync(request with { Scope = null }, provider, format, cancellationToken).ConfigureAwait(false);
        return new OwnedDataReader(reader) { Scope = request.Scope, ScopeCancellation = cancellationToken };
    }

    private static void ValidateProjectionRead(DataEndpointReadRequest request, IDataEndpointReaderProvider? provider)
    {
        if (request.DerivedCsv is { } projection
            && (provider is not DelimitedReaderProvider || request.IndexedRead is not null || request.TimestampWindow is not null))
        {
            var property = projection.Asset.Lineage.FirstOrDefault(lineage => lineage.IsComputed);
            throw new CsvProjectionException(projection.Asset.Id, string.Join(".", property?.TargetPath ?? []),
                "Computed projections require a delimited source and an ordinary row read.");
        }
    }

    private static void ValidateTimestampWindow(DataEndpointReadRequest request, IDataEndpointReaderProvider? provider)
    {
        if (request.IndexedRead is not null)
            throw new NotSupportedException("An indexed lookup cannot be combined with a timestamp window read.");
        if (provider?.SupportsTimestampWindow != true)
            throw new NotSupportedException($"The reader for endpoint '{request.Endpoint.Id}' does not support timestamp window reads.");
    }

    private async ValueTask<IDataReader> OpenIndexedAsync(DataEndpointReadRequest request, IndexedRead read,
        IDataEndpointReaderProvider? provider, ResolvedDataFormat format, CancellationToken cancellationToken)
    {
        var endpoint = request.Endpoint;
        if (provider is not IDataEndpointIndexedReaderProvider indexedProvider)
            throw new NotSupportedException($"The reader for endpoint '{endpoint.Id}' does not support indexed lookups.");

        var equalities = ResolveEqualities(request.Schema, read);
        if (read.PartitionFilter is { } keep)
        {
            if (endpoint.Location is not PathLocation partitions)
                throw new NotSupportedException("Path partition filtering requires a path-based endpoint.");
            request = request with { Endpoint = endpoint with { Location = partitions with { Paths = partitions.Paths.Where(keep).ToArray() } } };
        }

        var plan = Bind(indexedProvider, request.Schema);
        var context = new IndexedReaderOpenContext(request, format, _streams, equalities) { FieldBindings = plan.NativeBindings };
        var reader = await indexedProvider.OpenIndexedAsync(context, cancellationToken).ConfigureAwait(false);
        BindBinaryFields(plan, reader);
        return plan.HasBindings ? new OwnedDataReader(reader, [], plan) : reader;
    }

    private async ValueTask<IDataReader> OpenOrdinaryAsync(DataEndpointReadRequest request,
        IDataEndpointReaderProvider? provider, ResolvedDataFormat format, CancellationToken cancellationToken)
    {
        var endpoint = request.Endpoint;
        if (_categories.Enabled && provider is not DelimitedReaderProvider)
            throw new CategoryDecodingNotSupportedException();
        if (provider is null) throw UnsupportedEndpoint(endpoint, format);

        request = await PrepareSchemaAsync(request, cancellationToken).ConfigureAwait(false);
        var plan = Bind(provider, request.Schema);
        var opened = new List<Stream>();
        try
        {
            var batch = await OpenPathStreamsAsync(endpoint, provider, opened, cancellationToken).ConfigureAwait(false);
            var context = new ReaderOpenContext(request, format, opened)
            {
                FieldBindings = plan.NativeBindings,
                BatchStreams = batch
            };
            IDataReader OwnReader(IDataReader reader, IReadOnlyDictionary<string, int>? sourceOrdinals = null)
            {
                BindBinaryFields(plan, reader);
                return new OwnedDataReader(reader, opened.Cast<IDisposable>().ToArray(), plan, sourceOrdinals);
            }

            if (request.DerivedCsv is not null && provider is DelimitedReaderProvider delimited)
                return await delimited.OpenProjectedAsync(context, OwnReader, cancellationToken).ConfigureAwait(false);

            var reader = await provider.OpenAsync(context, cancellationToken).ConfigureAwait(false);
            return OwnReader(reader);
        }
        catch
        {
            ResourceDisposal.Run(opened.Select(stream => (Action)stream.Dispose), suppressFailures: true);
            throw;
        }
    }

    private ValueTask<DataEndpointReadRequest> PrepareSchemaAsync(DataEndpointReadRequest request, CancellationToken cancellationToken)
    {
        if (request.DerivedCsv is { } projection)
            request = request with { Schema = projection.SourceSchema };
        return _categories.Enabled
            ? new CategoryTableLoader(_streams, _formats, _providers, _categories).ExpandAsync(request, cancellationToken)
            : ValueTask.FromResult(request);
    }

    private async ValueTask<IReadOnlyList<Func<Stream>>?> OpenPathStreamsAsync(DataEndpoint endpoint,
        IDataEndpointReaderProvider provider, List<Stream> opened, CancellationToken cancellationToken)
    {
        if (endpoint.Location is not PathLocation paths)
            return null;
        if (paths.Paths.Count == 0)
            throw new NotSupportedException($"Endpoint '{endpoint.Id}' does not expose readable paths, inline data, or a connection.");

        var globs = ResolveGlobs(endpoint, provider, paths);
        List<Func<Stream>>? batch = globs is null ? null : [];
        for (var index = 0; index < paths.Paths.Count; index++)
        {
            if (globs?[index] is { } glob)
            {
                batch!.AddRange(glob.Expand(endpoint.Id, cancellationToken));
                continue;
            }

            var stream = await _streams.OpenAsync(paths.Paths[index], cancellationToken).ConfigureAwait(false);
            opened.Add(stream);
            batch?.Add(() => stream);
        }

        return batch;
    }

    private LocalFileGlob?[]? ResolveGlobs(DataEndpoint endpoint, IDataEndpointReaderProvider provider, PathLocation paths)
    {
        if (provider is not DelimitedReaderProvider || endpoint.Kind != EndpointKind.File || !paths.AllowsGlobPatterns)
            return null;

        var baseDirectory = _localGlobBaseDirectory;
        if (baseDirectory is null && _streams is DefaultEndpointStreamResolver)
            baseDirectory = Directory.GetCurrentDirectory();
        if (baseDirectory is null)
            return null;

        var globs = paths.Paths.Select(path => LocalFileGlob.Parse(path, baseDirectory)).ToArray();
        return globs.Any(glob => glob is not null) ? globs : null;
    }

    private void BindBinaryFields(ReaderBindingPlan plan, IDataReader reader)
    {
        try
        {
            plan.BindBinaryFields(reader, _valueConverters);
        }
        catch
        {
            ResourceDisposal.Run([reader.Dispose], suppressFailures: true);
            throw;
        }
    }

    private ReaderBindingPlan Bind(IDataEndpointReaderProvider reader, DataSchema? schema)
        => ReaderBindingPlan.Create(reader, schema, _representationProfiles, _valueConverters, _bindingCatalog);

    private static IReadOnlyList<ResolvedIndexedEquality> ResolveEqualities(DataSchema? schema, IndexedRead read)
    {
        if (schema is null || read.Equalities is not { Count: > 0 })
            throw new ArgumentException("An indexed lookup requires a schema and at least one equality.", nameof(read));

        var result = new List<ResolvedIndexedEquality>();
        foreach (var equality in read.Equalities)
        {
            ArgumentNullException.ThrowIfNull(equality);
            ArgumentNullException.ThrowIfNull(equality.Value);
            var indexes = schema.Indexes.Where(index => index.Property == equality.Property && index.Kind == equality.Kind).ToArray();
            var fields = schema.Fields.Select((field, ordinal) => (field, ordinal))
                .Where(item => item.field.Name == equality.Property).ToArray();
            if (indexes.Length != 1 || fields.Length != 1)
                throw new ArgumentException($"Expected one declared {equality.Kind} index on schema property '{equality.Property}'.", nameof(read));

            result.Add(new(indexes[0], fields[0].field, fields[0].ordinal, equality.Value));
        }

        return result.AsReadOnly();
    }

    private static IDataEndpointReaderProvider[] DefaultProviders() =>
    [
        new InlineReaderProvider(),
        new DelimitedReaderProvider()
    ];

    private static NotSupportedException UnsupportedEndpoint(DataEndpoint endpoint, ResolvedDataFormat format) =>
        KnownFormatRegistry.Find(endpoint, format) is { } known
            ? new ReaderProviderUnavailableException(known)
            : endpoint.Location is PathLocation
                ? new NotSupportedException(string.IsNullOrEmpty(format.Name)
                ? $"The format of endpoint '{endpoint.Id}' could not be determined."
                : $"Resource format '{format.Name}' is not supported for endpoint '{endpoint.Id}'.")
                : new NotSupportedException(
                    $"Endpoint '{endpoint.Id}' does not expose readable paths, inline data, or a connection.");
}
