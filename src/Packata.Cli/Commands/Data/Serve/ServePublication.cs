using System.Net;
using Packata.Core.Contracts;
using Packata.OpenDataContract.ServerTypes;
using OdcsContract = Packata.OpenDataContract.DataContract;

namespace Packata.Cli;

internal sealed record ServePublication(ApiServer Server, Uri Url, string Format)
{
    internal static ServePublication Select(ContractSource source, string serverName, int assetCount)
    {
        if (source.NativeDocument is not OdcsContract contract
            || contract.Servers.Where(server => server.Server == serverName).ToArray() is not [ApiServer server])
            throw Invalid("Select a unique ODCS server of type 'api' with --publish-server.");
        if (assetCount != 1)
            throw Invalid("--publish-server requires exactly one asset for the declared data route.");

        return new(server, ReadUrl(server), ReadFormat(server));
    }

    private static Uri ReadUrl(ApiServer server)
    {
        if (Uri.TryCreate(server.Location, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttp
            && url is { Host.Length: > 0, Port: > 0, UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 })
            return url;

        throw Invalid("The publication server location must be an absolute HTTP URL without credentials, a query, or a fragment.");
    }

    private static string ReadFormat(ApiServer server)
    {
        var properties = server.CustomProperties.Where(property => property.Vendor == "packata" && property.Property == "format").ToArray();
        if (properties is [{ Value: string format }] && format is "ndjson" or "avro" or "arrow")
            return format;

        throw Invalid("The publication server requires one Packata format property with value ndjson, avro, or arrow.");
    }

    internal IPAddress Address => Url.IsLoopback && IPAddress.TryParse(Url.Host, out var address)
        ? address : IPAddress.Loopback;

    internal MappingResult<DataContract> MapSources(ContractSource source, CancellationToken cancellationToken)
    {
        var document = (OdcsContract)source.NativeDocument;
        var servers = document.Servers;
        document.Servers = servers.Where(server => !ReferenceEquals(server, Server)).ToList();
        try { return ContractSelection.Map(source, cancellationToken); }
        finally { document.Servers = servers; }
    }

    internal static ContractOperationException Invalid(string message) => new("CLI140", "servers", message);
}
