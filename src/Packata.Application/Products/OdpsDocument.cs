using System.Text.Json;
using System.Text.Json.Serialization;
using Packata.Core.Contracts;
using Packata.Core.Products;

namespace Packata.Application.Products;

/// <summary>Native ODPS metadata. Additional native fields retain their original JSON values.</summary>
public class OdpsMetadata
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement> AdditionalProperties { get; set; } = [];

    internal ExtensionMetadata Extensions() => ExtensionMetadata.For("odps",
        JsonSerializer.SerializeToElement(this, GetType(), ProductDocumentService.SerializerOptions).EnumerateObject()
            .ToDictionary(item => item.Name, item => (object?)item.Value.Clone()));
}

public class OdpsAnnotatedMetadata : OdpsMetadata
{
    public List<string>? Tags { get; set; }
    public List<OdpsCustomProperty>? CustomProperties { get; set; }
    public List<OdpsAuthoritativeDefinition>? AuthoritativeDefinitions { get; set; }
}

public sealed class OdpsCustomProperty : OdpsMetadata
{
    public string? Id { get; set; }
    public string Property { get; set; } = "";
    public JsonElement Value { get; set; }
    public string? Description { get; set; }
    public string? Vendor { get; set; }
}

public sealed class OdpsAuthoritativeDefinition : OdpsMetadata
{
    public string? Id { get; set; }
    public string Type { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Description { get; set; }
}

public sealed class OdpsSynonym : OdpsMetadata
{
    public string? Id { get; set; }
    public string Synonym { get; set; } = "";
    public string? Description { get; set; }
    public string? Locale { get; set; }
    public string? Source { get; set; }
    public string? Status { get; set; }
    public List<OdpsCustomProperty>? CustomProperties { get; set; }
}

public sealed class OdpsContext : OdpsMetadata
{
    public string? Instructions { get; set; }
    public List<OdpsVerifiedStatement>? VerifiedStatements { get; set; }
    public List<OdpsContextConstraint>? Constraints { get; set; }
}

public sealed class OdpsVerifiedStatement : OdpsAnnotatedMetadata
{
    public string? Id { get; set; }
    public string Question { get; set; } = "";
    public string? Answer { get; set; }
}

public sealed class OdpsContextConstraint : OdpsAnnotatedMetadata
{
    public string? Id { get; set; }
    public string Constraint { get; set; } = "";
}

public sealed class OdpsSupport : OdpsAnnotatedMetadata
{
    public string? Id { get; set; }
    public string Channel { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Description { get; set; }
    public string? Tool { get; set; }
    public string? Scope { get; set; }
    public string? InvitationUrl { get; set; }
}

public sealed class OdpsTeam : OdpsAnnotatedMetadata
{
    public string? Name { get; set; }
    public string? Description { get; set; }
    public List<OdpsTeamMember>? Members { get; set; }
}

public sealed class OdpsTeamMember : OdpsAnnotatedMetadata
{
    public string? Id { get; set; }
    public string Username { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? Role { get; set; }
    public string? DateIn { get; set; }
    public string? DateOut { get; set; }
    public string? ReplacedByUsername { get; set; }
}

public sealed class OdpsDescription : OdpsMetadata
{
    public string? Purpose { get; set; }
    public string? Usage { get; set; }
    public string? Limitations { get; set; }
    public List<OdpsCustomProperty>? CustomProperties { get; set; }
    public List<OdpsAuthoritativeDefinition>? AuthoritativeDefinitions { get; set; }
}

public sealed class OdpsContractReference
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
}

public class OdpsInputPort : OdpsAnnotatedMetadata
{
    public string Name { get; set; } = "";
    public string? Id { get; set; }
    public string? Version { get; set; }
    public string? ContractId { get; set; }
    public bool? Deprecated { get; set; }
}

public sealed class OdpsOutputPort : OdpsInputPort
{
    public string? Description { get; set; }
    public string? Type { get; set; }
    public List<OdpsContractReference>? InputContracts { get; set; }
    public List<OdpsSbom>? Sbom { get; set; }
    public OdpsContext? Context { get; set; }
    public List<OdpsSynonym>? Synonyms { get; set; }
}

public sealed class OdpsSbom : OdpsAnnotatedMetadata
{
    public string? Id { get; set; }
    public string? Type { get; set; }
    public string? Url { get; set; }
}

public sealed class OdpsManagementPort : OdpsAnnotatedMetadata
{
    public string Name { get; set; } = "";
    public string? Id { get; set; }
    public string Content { get; set; } = "";
    public string? Type { get; set; }
    public string? Url { get; set; }
    public string? Channel { get; set; }
    public string? Description { get; set; }
    public bool? Deprecated { get; set; }
}

public sealed class OdpsDocument : OdpsAnnotatedMetadata
{
    public string ApiVersion { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? Status { get; set; }
    public bool? Deprecated { get; set; }
    public string? Domain { get; set; }
    public string? Type { get; set; }
    public string? Tenant { get; set; }
    public OdpsDescription? Description { get; set; }
    public OdpsContext? Context { get; set; }
    public List<OdpsSynonym>? Synonyms { get; set; }
    public List<OdpsSupport>? Support { get; set; }
    public OdpsTeam? Team { get; set; }
    public string? ProductCreatedTs { get; set; }
    public List<OdpsInputPort>? InputPorts { get; set; }
    public List<OdpsOutputPort>? OutputPorts { get; set; }
    public List<OdpsManagementPort>? ManagementPorts { get; set; }

    public DataProduct ToCanonicalProduct()
    {
        var ports = (InputPorts ?? []).Select(port => MapPort(port, PortDirection.Input))
            .Concat((OutputPorts ?? []).Select(port => MapPort(port, PortDirection.Output))).ToArray();
        return new(new(Id, Name, Version, Status, Deprecated == true),
            new(Domain, Type, Tenant, Description?.Purpose, Description?.Usage, Description?.Limitations, Tags ?? []),
            ports, (ManagementPorts ?? []).Select(port => new ManagementPort(port.Name, port.Id, port.Content,
                port.Type, port.Url, port.Channel, port.Description, port.Deprecated == true, port.Extensions())).ToArray(),
            Team is null ? null : new Ownership(Team.Name, (Team.Members ?? []).Select(member => member.Role)
                .OfType<string>().Distinct().ToArray()), Extensions());
    }

    private static DataPort MapPort(OdpsInputPort port, PortDirection direction)
    {
        var output = port as OdpsOutputPort;
        return new(port.Name, direction, port.Id, port.Version,
            port.ContractId is null ? null : new ContractReference(port.ContractId, port.Version), port.Deprecated == true,
            output?.Description, output?.Type,
            (output?.InputContracts ?? []).Select(reference => new ContractReference(reference.Id, reference.Version)).ToArray(),
            (output?.Sbom ?? []).Select(item => new SoftwareBillOfMaterials(item.Id, item.Type, item.Url, item.Extensions())).ToArray(),
            port.Extensions());
    }
}
