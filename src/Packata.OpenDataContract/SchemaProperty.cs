using YamlDotNet.Core;
using YamlDotNet.Serialization;

namespace Packata.OpenDataContract;

public class SchemaProperty : SchemaBaseProperty
{
    /// <summary>Optional experimental RFC-0069 unit token, preserved verbatim.</summary>
    /// <value>The unit of the property values, when declared.</value>
    [YamlMember(ScalarStyle = ScalarStyle.DoubleQuoted)]
    public string? Unit { get; set; }
}
