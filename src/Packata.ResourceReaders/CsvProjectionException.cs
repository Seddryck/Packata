namespace Packata.ResourceReaders;

/// <summary>Reports a failure preparing or evaluating an Expressif CSV projection.</summary>
public sealed class CsvProjectionException : FormatException
{
    internal CsvProjectionException(string asset, string property, string message, Exception? inner = null)
        : base($"CSV projection for asset '{asset}', property '{property}': {message}", inner) { }
}
