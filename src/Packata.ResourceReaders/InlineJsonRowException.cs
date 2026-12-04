namespace Packata.ResourceReaders;

internal sealed class InlineJsonRowException(string endpointId, int rowNumber, Exception innerException)
    : FormatException($"Inline endpoint '{endpointId}' row {rowNumber} is invalid: {innerException.Message}", innerException)
{
    internal int RowNumber => rowNumber;
}
