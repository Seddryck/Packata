using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Serialization;
using Packata.Core.Storage;
using Packata.OpenDataContract.ServerTypes;
using Packata.OpenDataContract.Validation;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using YamlDotNet.Serialization.NodeDeserializers;

namespace Packata.OpenDataContract.Serialization.Yaml;

internal class DataContractSerializer : IDataContractSerializer
{
    public DataContract Deserialize(StreamReader reader, IDocumentContainer container, IStorageProvider provider)
    {
        var yaml = reader.ReadToEnd();
        var syntax = DataContractValidator.ValidateYamlStructure(yaml);

        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(new DataContractNamingConvention())
            .WithTypeConverter(AdapterMapping.MetadataYamlConverter.Reader)
            .WithAttributeOverride(typeof(SchemaBaseProperty), nameof(SchemaBaseProperty.Examples), new YamlConverterAttribute(typeof(AdapterMapping.MetadataYamlConverter)))
            .WithAttributeOverride(typeof(CustomProperty), nameof(CustomProperty.Value), new YamlConverterAttribute(typeof(AdapterMapping.MetadataYamlConverter)))
            .WithTypeDiscriminatingNodeDeserializer((o) =>
            {
                new ServerTypeDiscriminator().Execute(o);
            })
            .WithTypeConverter(new QualityRuleConverter())
            .WithTypeConverter(new ContextConverter())
            .WithTypeConverter(new TeamConverter())
            .WithTypeConverter(new CustomPropertyListConverter())
            .WithTypeConverter(new EnumerationValueConverter())
            .WithTypeConverter(new TagEntriesConverter(syntax))
            .IncludeNonPublicProperties()
            .WithAttributeOverride(typeof(SchemaProperty), nameof(SchemaProperty.LogicalType), new YamlIgnoreAttribute())
            .WithAttributeOverride(typeof(SchemaProperty), "LogicalTypeDiscriminator", new YamlMemberAttribute() { Alias = "logicalType" })
            .IgnoreUnmatchedProperties()
            .Build();

        var dataContract = deserializer.Deserialize<DataContract>(yaml)
                          ?? throw new YamlDotNet.Core.YamlException("The YAML data is not valid.");
        PackataPropertyValues.Normalize(dataContract, syntax);
        DataContractValidator.Validate(dataContract);
        return dataContract;
    }

    public string Serialize(DataContract dataContract)
    {
        ArgumentNullException.ThrowIfNull(dataContract);

        return new SerializerBuilder()
            .WithQuotingNecessaryStrings()
            .WithTypeConverter(AdapterMapping.MetadataYamlConverter.Writer)
            .WithNamingConvention(new DataContractNamingConvention())
            .WithTypeConverter(new QualityRuleConverter())
            .WithTypeConverter(new ContextConverter())
            .WithTypeConverter(new TeamConverter())
            .WithTypeConverter(new CustomPropertyListConverter())
            .WithTypeConverter(new EnumerationValueConverter())
            .WithTypeConverter(new TagEntriesConverter())
            .IncludeNonPublicProperties()
            .WithAttributeOverride(typeof(SchemaProperty), nameof(SchemaProperty.LogicalType), new YamlIgnoreAttribute())
            .WithAttributeOverride(typeof(SchemaProperty), "LogicalTypeDiscriminator", new YamlMemberAttribute { Alias = "logicalType" })
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
            .Build()
            .Serialize(dataContract);
    }
}
