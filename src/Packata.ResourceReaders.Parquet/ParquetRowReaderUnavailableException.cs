namespace Packata.ResourceReaders.Parquet;

/// <summary>Indicates that Parquet row reading is unavailable on Alpine Linux.</summary>
public sealed class ParquetRowReaderUnavailableException()
    : PlatformNotSupportedException("Parquet row reading is unavailable on Alpine Linux. Parquet schema inference is available.");
