using Packata.Core.Contracts;

namespace Packata.Core.Products;

public sealed record ProductIdentity(string Id, string? Name, string? Version, string? Status, bool Deprecated = false);
public sealed record ProductMetadata(string? Domain, string? Type, string? Tenant, string? Purpose,
    string? Usage, string? Limitations, IReadOnlyList<string> Tags);
public enum PortDirection
{
    Input,
    Output
}
public sealed record ContractReference(string Id, string? Version);
public sealed record SoftwareBillOfMaterials(string? Id, string? Type, string? Url, ExtensionMetadata Extensions);
public sealed record DataPort(string Name, PortDirection Direction, string? Id, string? Version,
    ContractReference? Contract, bool Deprecated, string? Description, string? Type,
    IReadOnlyList<ContractReference> Dependencies, IReadOnlyList<SoftwareBillOfMaterials> Software,
    ExtensionMetadata Extensions);
public sealed record ManagementPort(string Name, string? Id, string Content, string? Type, string? Url,
    string? Channel, string? Description, bool Deprecated, ExtensionMetadata Extensions);
public sealed record DataProduct(ProductIdentity Identity, ProductMetadata Metadata,
    IReadOnlyList<DataPort> Ports, IReadOnlyList<ManagementPort> ManagementPorts, Ownership? Ownership,
    ExtensionMetadata Extensions);
