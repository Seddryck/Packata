using Packata.Core;
using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Packata.OpenDataContract;

public class ServiceLevelAgreementProperty
{
    [Label("ID")]
    public string? Id { get; set; }

    [Label("Property")]
    public required string Property { get; set; }

    [Label("Value")]
    public required object Value { get; set; }

    [Label("Description")]
    public string? Description { get; set; }

    [Label("Extended Value")]
    public object? ValueExt { get; set; }

    [Label("Unit")]
    [YamlMember(ScalarStyle = ScalarStyle.DoubleQuoted)]
    public string? Unit { get; set; }

    [Label("Element")]
    public string? Element { get; set; }

    [Label("Availability Element")]
    public string? AvailabilityElement { get; set; }

    [Label("Driver")]
    public string? Driver { get; set; }

    [Label("Scheduler")]
    public string? Scheduler { get; set; }

    [Label("Schedule")]
    public string? Schedule { get; set; }

    [Label("Authoritative Definitions")]
    public List<AuthoritativeDefinition> AuthoritativeDefinitions { get; set; } = [];

    [Label("Custom Properties")]
    public CustomProperties CustomProperties { get; set; } = [];
}
