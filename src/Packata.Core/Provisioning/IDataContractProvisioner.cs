using Packata.Core.Contracts;

namespace Packata.Core.Provisioning;

[Flags]
public enum ContractConstraintOptions
{
    None = 0,
    PrimaryKey = 1,
    Required = 2,
    Unique = 4,
    Checks = 8,
    ForeignKeys = 16,
    All = PrimaryKey | Required | Unique | Checks | ForeignKeys
}

public sealed record ContractProvisioningOptions(
    ContractConstraintOptions Constraints = ContractConstraintOptions.All,
    bool Descriptions = true)
{
    public RelationalPartitionPolicy? PartitionPolicy { get; init; }
    /// <summary>Use connection endpoint qualifiers when naming target database objects.</summary>
    /// <value>True by default. A separate target can use its own default namespace.</value>
    public bool UseSourceQualifiers { get; init; } = true;
}

public sealed record ProvisioningDiagnostic(
    string Code,
    string AssetId,
    string Message)
{
    public string? SourcePath { get; init; }
}

public sealed record SchemaProvisioningPlan(
    string Script,
    IReadOnlyList<ProvisioningDiagnostic> Diagnostics)
{
    public IReadOnlyList<ProvisioningSqlCommand>? Commands { get; init; }
}

public sealed record ProvisioningSqlCommand(string CommandText, string Operation, string? ObjectName, bool IsProceduralBlock);

public interface IDataContractProvisioner
{
    SchemaProvisioningPlan PlanSchema(
        DataContract contract,
        ContractProvisioningOptions? options = null);

    void DeploySchema(SchemaProvisioningPlan plan);

    IReadOnlyList<ProvisioningDiagnostic> DeploySchema(
        DataContract contract,
        ContractProvisioningOptions? options = null);

    Task<IReadOnlyList<ProvisioningDiagnostic>> LoadDataAsync(
        DataContract contract,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProvisioningDiagnostic>> ExecuteAsync(
        DataContract contract,
        ContractProvisioningOptions? options = null,
        CancellationToken cancellationToken = default);
}
