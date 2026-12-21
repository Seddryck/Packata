using Packata.Core.Storage;

namespace Packata.DataPackage.Serialization;

internal interface IDescriptorSerializer : IDataPackageSerializer
{
    T DeserializeDescriptor<T>(StreamReader reader, IDocumentContainer container, IStorageProvider provider)
        where T : class;
}
