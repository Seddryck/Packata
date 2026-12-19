using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Packata.OpenDataContract;

public class SchemaProperty : SchemaBaseProperty
{
    /// <summary>Stable identifier used by property-level ODCS references.</summary>
    /// <value>The property ID, when declared.</value>
    public string? Id { get; set; }

    /// <summary>Optional experimental RFC-0069 unit token, preserved verbatim.</summary>
    /// <value>The unit of the property values, when declared.</value>
    [YamlMember(ScalarStyle = ScalarStyle.DoubleQuoted)]
    public string? Unit { get; set; }
}
