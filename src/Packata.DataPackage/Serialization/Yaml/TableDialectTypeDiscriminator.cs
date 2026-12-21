using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using YamlDotNet.Serialization.BufferedDeserialization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Packata.DataPackage.Serialization.Yaml;
internal class TableDialectTypeDiscriminator : ITypeDiscriminator
{
    private static Dictionary<string, Type> GetValueMappings()
        => new()
        {
            { "database", typeof(TableDatabaseDialect)},
            { "delimited", typeof(TableDelimitedDialect)},
            { TableSpreadsheetDialect.DialectType, typeof(TableSpreadsheetDialect)},
            { TableStructuredDialect.DialectType, typeof(TableStructuredDialect)}
        };

    public void Execute(ITypeDiscriminatingNodeDeserializerOptions options)
        => Execute(options, false);

    internal void Execute(ITypeDiscriminatingNodeDeserializerOptions options, bool inferType)
    {
        if (inferType)
            options.AddTypeDiscriminator(new StandaloneDialectDiscriminator());
        else
            options.AddKeyValueTypeDiscriminator<TableDialect>("type", GetValueMappings());
    }

    private sealed class StandaloneDialectDiscriminator : YamlDotNet.Serialization.BufferedDeserialization.TypeDiscriminators.ITypeDiscriminator
    {
        public Type BaseType => typeof(TableDialect);

        public bool TryDiscriminate(IParser parser, out Type? suggestedType)
        {
            suggestedType = null;
            if (!parser.TryConsume<MappingStart>(out _))
                return false;

            var keys = new HashSet<string>();
            string? explicitType = null;
            while (!parser.TryConsume<MappingEnd>(out _))
            {
                var key = parser.Consume<Scalar>().Value;
                keys.Add(key);
                if (key == "type")
                    explicitType = parser.Consume<Scalar>().Value;
                else
                    parser.SkipThisAndNestedEvents();
            }

            if (explicitType is not null)
            {
                if (!GetValueMappings().TryGetValue(explicitType, out suggestedType))
                    throw new YamlException($"Unknown dialect type: {explicitType}");
            }
            else
            {
                suggestedType = keys.Overlaps(["property", "itemType", "itemKeys"]) ? typeof(TableStructuredDialect)
                    : keys.Overlaps(["sheetNumber", "sheetName"]) ? typeof(TableSpreadsheetDialect)
                    : keys.Contains("table") ? typeof(TableDatabaseDialect)
                    : typeof(TableDelimitedDialect);
            }
            return true;
        }
    }
}
