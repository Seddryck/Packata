using Packata.ResourceReaders.Avro.Providers;

namespace Packata.ResourceReaders.Avro;

public static class ResourceReaderFactoryOptionsExtensions
{
    public static ResourceReaderFactoryOptions AddAvro(this ResourceReaderFactoryOptions options) =>
        options.AddProvider(new AvroReaderProvider());
}
