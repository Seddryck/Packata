using System.Buffers;
using System.Globalization;
using System.Text;
using Packata.Core.Contracts;

namespace Packata.OpenDataContract.Mapping;

internal static class LineageMapper
{
    internal static FieldLineage[] Map(SchemaObject schema, IReadOnlyList<SchemaObject> schemas,
        ICollection<MappingDiagnostic> diagnostics)
        => schema.Properties.Where(property => property.SemanticType != "measure")
            .SelectMany(property => Map(property, [property.PhysicalName ?? property.Name], schemas, diagnostics,
            $"schema/{schema.Name}/properties/{property.Name}")).ToArray();

    private static IEnumerable<FieldLineage> Map(SchemaBaseProperty property, string[] path,
        IReadOnlyList<SchemaObject> schemas, ICollection<MappingDiagnostic> diagnostics, string diagnosticPath)
    {
        if (property.TransformSourceObjects is not null || property.TransformLogic is not null || property.TransformDescription is not null)
            yield return MapTransformation(property, path, schemas, diagnostics, diagnosticPath);

        foreach (var (child, segment, diagnosticSegment) in Children(property))
        {
            foreach (var lineage in Map(child, [..path, segment], schemas, diagnostics, $"{diagnosticPath}/{diagnosticSegment}"))
                yield return lineage;
        }
    }

    private static IEnumerable<(SchemaBaseProperty Property, string Segment, string DiagnosticSegment)> Children(SchemaBaseProperty property)
    {
        foreach (var child in property.Properties)
            yield return (child, child.PhysicalName ?? child.Name, $"properties/{child.Name}");

        if (property.Items is { } items)
            yield return (items, "[]", $"items/{items.Name}");

        if (property.Map is { } map)
        {
            yield return (map.Key, "key", $"map/key/{map.Key.Name}");
            yield return (map.Value, "value", $"map/value/{map.Value.Name}");
        }
    }

    private static FieldLineage MapTransformation(SchemaBaseProperty property, string[] path,
        IReadOnlyList<SchemaObject> schemas, ICollection<MappingDiagnostic> diagnostics, string diagnosticPath)
    {
        var references = (property.TransformSourceObjects ?? []).ToArray();
        if (FieldLineage.IsUnitConversionLogic(property.TransformLogic))
        {
            return new(path, references.Select(reference => new LineageSource(reference, null, [])).ToArray(), property.TransformLogic, property.TransformDescription)
            {
                UnitConversion = property.TransformLogic?.Trim() is "ucum::unit-conversion" or "unit::conversion" ? new() : null,
            };
        }
        references = references.Distinct(StringComparer.Ordinal).ToArray();
        var matches = references.Select(reference =>
            schemas.Where(schema => schema.Name == reference || schema.PhysicalName == reference).ToArray()).ToArray();
        var fields = references.Select(_ => new List<string>()).ToArray();
        var resolved = TryResolve(property.TransformLogic, matches, fields, out var identity);
        if (!resolved && !CanResolveAtReadTime(property.TransformLogic, references, matches))
        {
            diagnostics.Add(new("ODCS009", MappingSeverity.Warning, diagnosticPath,
                "Transformation columns could not be resolved unambiguously. The declared sources and transformation metadata were retained."));
        }

        var sources = references.Select((reference, index) => new LineageSource(
            reference,
            matches[index].Length == 1 ? matches[index][0].Name : null,
            resolved ? fields[index].Distinct(StringComparer.Ordinal).ToArray() : [])).ToArray();
        return new(path, sources, property.TransformLogic, property.TransformDescription, resolved && identity);
    }

    private static bool CanResolveAtReadTime(string? logic, string[] references, SchemaObject[][] matches)
    {
        if (FieldLineage.GetExpressifExpression(logic) is null) return false;
        if (matches is [{ Length: 1 }]) return true;
        return references is [var reference] && reference.IndexOf("#/schema/", StringComparison.Ordinal) > 0;
    }

    private static bool TryResolve(string? logic, SchemaObject[][] matches, List<string>[] fields, out bool identity)
    {
        identity = false;
        if (logic is null || matches.Length == 0 || matches.Any(match => match.Length != 1) || !TryReadIdentifiers(logic, out var identifiers))
            return false;

        foreach (var identifier in identifiers)
        {
            var candidates = matches.SelectMany((match, index) => match[0].Properties
                .Where(property => property.SemanticType != "measure" && (property.Name == identifier || property.PhysicalName == identifier))
                .Select(property => (Index: index, Field: property.PhysicalName ?? property.Name))).ToArray();
            if (candidates.Length != 1) return false;
            fields[candidates[0].Index].Add(candidates[0].Field);
        }

        identity = identifiers is [var identifierName] && identifierName == logic.Trim();
        return true;
    }

    // ODCS permits arbitrary text. Only infer edges for operands separated by arithmetic operators.
    private static bool TryReadIdentifiers(string logic, out List<string> identifiers)
    {
        identifiers = [];
        var remaining = logic.AsSpan().Trim();
        while (true)
        {
            if (remaining.IsEmpty) return false;

            var length = ReadIdentifier(remaining);
            if (length > 0)
                identifiers.Add(remaining[..length].ToString());
            else
                length = ReadNumber(remaining);

            if (length == 0) return false;
            remaining = remaining[length..].TrimStart();
            if (remaining.IsEmpty) return true;
            if (remaining[0] is not ('+' or '-' or '*' or '/' or '%')) return false;
            remaining = remaining[1..].TrimStart();
        }
    }

    private static int ReadIdentifier(ReadOnlySpan<char> text)
    {
        // Initial characters are Unicode letters or underscore. Continuation characters
        // additionally allow decimal digits and combining marks, including supplementary scalars.
        if (Rune.DecodeFromUtf16(text, out var first, out var length) != OperationStatus.Done
            || !IsIdentifierStart(first)) return 0;

        while (Rune.DecodeFromUtf16(text[length..], out var next, out var consumed) == OperationStatus.Done
            && (IsIdentifierStart(next) || Rune.GetUnicodeCategory(next) is UnicodeCategory.DecimalDigitNumber
                or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark))
            length += consumed;

        return length;
    }

    private static bool IsIdentifierStart(Rune rune) => Rune.IsLetter(rune) || rune.Value == '_';

    private static int ReadNumber(ReadOnlySpan<char> text)
    {
        var length = 0;
        while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
        if (length == 0 || length == text.Length || text[length] != '.') return length;

        var decimalPoint = length++;
        while (length < text.Length && char.IsAsciiDigit(text[length])) length++;
        return length == decimalPoint + 1 ? decimalPoint : length;
    }
}
