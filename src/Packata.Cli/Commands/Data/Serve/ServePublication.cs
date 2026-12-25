using Packata.Application;
using Packata.Core.Contracts;
using OdcsContract = Packata.OpenDataContract.DataContract;

namespace Packata.Cli;

internal static class ServePublication
{
    internal static OdcsPublication Select(ContractSource source, string serverName, int assetCount)
    {
        if (source.NativeDocument is not OdcsContract contract)
            throw Invalid("Select a unique ODCS server of type 'api' with --publish-server.");
        if (assetCount != 1)
            throw Invalid("--publish-server requires exactly one asset for the declared data route.");

        return OdcsPublication.Select(contract, serverName);
    }

    internal static MappingResult<DataContract> MapSources(this OdcsPublication publication, ContractSource source,
        CancellationToken cancellationToken)
    {
        var document = (OdcsContract)source.NativeDocument;
        var servers = document.Servers;
        document.Servers = servers.Where(server => server.Server != publication.Server).ToList();
        try { return ContractSelection.Map(source, cancellationToken); }
        finally { document.Servers = servers; }
    }

    internal static ContractOperationException Invalid(string message) => new("CLI140", "servers", message);
}
