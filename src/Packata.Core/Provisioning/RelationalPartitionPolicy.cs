namespace Packata.Core.Provisioning;

/// <summary>An explicit, versioned physical layout for a single canonical contract asset.</summary>
public sealed record RelationalPartitionPolicy(
    int Version,
    string Asset,
    string Engine,
    int ServerMajorVersion,
    string Strategy,
    IReadOnlyList<string> Keys,
    IReadOnlyList<RelationalPartition> Partitions)
{
    public string? Schema { get; init; }
    public bool DropIfExists { get; init; }
    public IReadOnlyList<RelationalPartitionSupport> SupportObjects { get; init; } = [];
}

public sealed record RelationalPartition(string Name, string Schema, string Kind,
    IReadOnlyList<RelationalPartitionValue>? Lower = null, IReadOnlyList<RelationalPartitionValue>? Upper = null);

/// <summary>A typed range endpoint. Its value uses the invariant string representation of its type.</summary>
public sealed record RelationalPartitionValue(string Type, string? Value = null);

public sealed record RelationalPartitionSupport(string Name, string Schema, string Kind, string Ownership);
