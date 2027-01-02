using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace Packata.OpenDataContract.Types;
/// <summary>
/// Additional metadata options for a logical type "date".
/// </summary>
public class IntegerLogicalType : BaseLogicalType<int>
{
    public IntegerLogicalType(Dictionary<string, object>? dict)
        : base(dict)
    { }

    protected override int? ConvertValue(object? value)
    {
        var text = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(text)) return null;
        if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var result)) return result;
        if (Core.Parsing.ScalarSyntax.IsNumber(text))
            throw new YamlDotNet.Core.YamlException("NUM005: logicalTypeOptions bound must be a signed 32-bit integer.");
        return null;
    }
}
