using Packata.OpenDataContract.ServerTypes;
using OdcsContract = Packata.OpenDataContract.DataContract;

namespace Packata.Application;

/// <summary>A contract-declared publication destination, independent of the listener and source.</summary>
public sealed record OdcsPublication(string Server, Uri Url, string Format)
{
    internal static OdcsPublication Select(OdcsContract contract, string serverName, bool remote = false)
    {
        if (contract.Servers.Where(server => server.Server == serverName).ToArray() is not [ApiServer server])
            throw Invalid("Select a unique ODCS server of type 'api' with --publish-server.");

        return new(serverName, ReadUrl(server.Location, remote), ReadFormat(server));
    }

    private static Uri ReadUrl(string location, bool remote)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var url)
            || !(url.Scheme == Uri.UriSchemeHttp || (remote && url.Scheme == Uri.UriSchemeHttps))
            || url is not { Host.Length: > 0, Port: > 0, UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 })
            throw Invalid("The publication server location must be an absolute HTTP URL without credentials, a query, or a fragment.");
        return url;
    }

    private static string ReadFormat(ApiServer server)
    {
        var properties = server.CustomProperties.Where(property => property.Vendor == "packata" && property.Property == "format").ToArray();
        if (properties is not [{ Value: string format }] || format is not ("ndjson" or "avro" or "arrow"))
            throw Invalid("The publication server requires one Packata format property with value ndjson, avro, or arrow.");

        return format;
    }

    private static DataPreviewSelectionException Invalid(string message) => new(DataPreviewSelectionFailure.Endpoint, message);
}
