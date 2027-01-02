using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Serialization;
using Packata.Core.Storage;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using YamlDotNet.Serialization.NodeDeserializers;

namespace Packata.DataPackage.Serialization.Yaml;

internal class DataPackageSerializer : IDescriptorSerializer
{
    public DataPackage Deserialize(StreamReader reader, IDocumentContainer container, IStorageProvider provider)
    {
        var dataPackage = Deserialize<DataPackage>(reader, container, provider, false);
        foreach (var resource in dataPackage.Resources)
            resource.Data = InlineDataNormalizer.Normalize(resource.Data);
        return dataPackage;
    }

    public T DeserializeDescriptor<T>(StreamReader reader, IDocumentContainer container, IStorageProvider provider)
        where T : class
    {
        var descriptor = Deserialize<T>(reader, container, provider, true);
        if (descriptor is Resource resource)
            resource.Data = InlineDataNormalizer.Normalize(resource.Data);
        return descriptor;
    }

    private static T Deserialize<T>(StreamReader reader, IDocumentContainer container, IStorageProvider provider, bool standalone)
        where T : class
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(new DataPackageNamingConvention())
            .WithAttemptingUnquotedStringTypeDeserialization()

            .WithTypeConverter(AdapterMapping.MetadataYamlConverter.Reader)
            .WithAttributeOverride(typeof(Field), nameof(Field.Example), new YamlConverterAttribute(typeof(AdapterMapping.MetadataYamlConverter)))
            .WithAttributeOverride(typeof(FieldCustomProperty), nameof(FieldCustomProperty.Value), new YamlConverterAttribute(typeof(AdapterMapping.MetadataYamlConverter)))
            .WithTypeDiscriminatingNodeDeserializer((o) =>
                {
                    new FieldTypeDiscriminator().Execute(o);
                    new TableDialectTypeDiscriminator().Execute(o, standalone);
                })
            .WithObjectFactory(new ResourcesObjectFactory(container.BaseUri.ToString()))
            .WithTypeConverter(new PathConverter(new PathFactory(container, provider)))
            .WithTypeConverter(new MissingValuesConverter())
            .WithTypeConverter(new SingleOrArrayConverter())
            .WithTypeConverter(new ConstraintsConverter())
            .WithTypeConverter(new CategoriesConverter())
            .WithTypeConverter(new CategoriesOrderedConverter())
            .WithTypeConverter(new CategoryMetadataConverter())
            .WithTypeConverter(new ConnectionConverter())
            .IgnoreUnmatchedProperties()
            .Build();

        return deserializer.Deserialize<T>(reader)
            ?? throw new YamlDotNet.Core.YamlException("The YAML data is not valid.");
    }
}
