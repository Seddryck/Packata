using System.Data;
using System.Globalization;
using Expressif;
using Expressif.Syntax;
using Packata.Core;
using Packata.Core.Contracts;
using PocketCsvReader;
using PocketCsvReader.Configuration;

namespace Packata.ResourceReaders.Providers;

internal sealed class ExpressifCsvProjection
{
    private readonly DataAsset _asset;
    private readonly string? _externalReference;
    private readonly bool _named;
    private readonly SourceField[] _source;
    private readonly NamedSchemaDataReader.Column[] _columns;
    private readonly ComputedColumn[] _computed;

    internal ExpressifCsvProjection(ReaderOpenContext context, bool named, bool decodeCategories)
    {
        var projection = context.Request.DerivedCsv!;
        _asset = projection.Asset;
        _externalReference = projection.ExternalReference;
        _named = named;
        _source = BindSourceFields(context, decodeCategories);
        SourceOrdinals = _source.GroupBy(field => field.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Ordinal, StringComparer.Ordinal);

        var outputs = _asset.Schema?.Fields ?? [];
        var transforms = ResolveTransforms(outputs);
        (_columns, _computed) = BuildColumns(outputs, transforms);
    }

    private static SourceField[] BindSourceFields(ReaderOpenContext context, bool decodeCategories)
    {
        var mapper = new RuntimeTypeMapper();
        return context.Schema!.Fields.Select((field, ordinal) =>
        {
            var type = context.FieldBindings.TryGetValue(ordinal, out var binding) ? binding.RuntimeType
                : decodeCategories && field.ValueDomain?.Entries?.Any(entry => entry.Label is not null) == true
                    ? typeof(string) : ResolveType(mapper, field);
            return new SourceField(field, ordinal, type);
        }).ToArray();
    }

    private Dictionary<DataField, string> ResolveTransforms(IReadOnlyList<DataField> outputs)
    {
        var duplicate = outputs.GroupBy(field => field.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
            throw Error(duplicate.Key, "Expected a unique output property name.");

        var transforms = new Dictionary<DataField, string>();
        foreach (var lineage in _asset.Lineage)
        {
            if (FieldLineage.GetExpressifExpression(lineage.Logic) is not { } expression) continue;
            var target = string.Join(".", lineage.TargetPath);
            var matches = lineage.TargetPath is [var name]
                ? outputs.Where(field => (field.PhysicalName ?? field.Name) == name).ToArray() : [];
            if (matches is not [var output] || !transforms.TryAdd(output, expression))
                throw Error(target, "Expected a unique top-level output property.");
        }
        return transforms;
    }

    private (NamedSchemaDataReader.Column[] Columns, ComputedColumn[] Computed) BuildColumns(
        IReadOnlyList<DataField> outputs, Dictionary<DataField, string> transforms)
    {
        var mapper = new RuntimeTypeMapper();
        var reserved = _source.Select(field => field.Name).Concat(outputs.Select(field => field.Name))
            .ToHashSet(StringComparer.Ordinal);
        var computed = new List<ComputedColumn>();
        var columns = new NamedSchemaDataReader.Column[outputs.Count];
        for (var index = 0; index < outputs.Count; index++)
        {
            var output = outputs[index];
            if (!transforms.TryGetValue(output, out var expression))
            {
                var input = FindSource(output.PhysicalName ?? output.Name, output.Name);
                columns[index] = new(output.Name, input.Name, input.RuntimeType, _named ? null : input.Ordinal);
                continue;
            }

            var nativeName = output.Name;
            // PocketCsvReader appends computed fields and requires names distinct from the physical headers.
            if (SourceOrdinals.ContainsKey(nativeName))
            {
                nativeName = $"__packata_{index}";
                while (!reserved.Add(nativeName)) nativeName += "_";
            }
            var outputType = output.LogicalType == "timestamp"
                && !output.Constraints.Any(constraint => constraint is { Kind: "timezone", Value: true })
                ? typeof(DateTime) : ResolveType(mapper, output);
            computed.Add(Compile(output.Name, nativeName, outputType, expression));
            columns[index] = new(output.Name, nativeName, outputType);
        }
        return (columns, computed.ToArray());
    }

    internal IReadOnlyDictionary<string, int> SourceOrdinals { get; }

    internal IDataReader Project(IDataReader reader) => new NamedSchemaDataReader(reader, _columns);

    internal void Register(ISchemaDescriptorBuilder schema)
    {
        foreach (var column in _computed)
        {
            var type = column.RuntimeType;
            if (type == typeof(string)) Add<string?>(schema, column);
            else if (type == typeof(bool)) Add<bool?>(schema, column);
            else if (type == typeof(int)) Add<int?>(schema, column);
            else if (type == typeof(long)) Add<long?>(schema, column);
            else if (type == typeof(decimal)) Add<decimal?>(schema, column);
            else if (type == typeof(float)) Add<float?>(schema, column);
            else if (type == typeof(double)) Add<double?>(schema, column);
            else if (type == typeof(DateOnly)) Add<DateOnly?>(schema, column);
            else if (type == typeof(TimeOnly)) Add<TimeOnly?>(schema, column);
            else if (type == typeof(DateTime)) Add<DateTime?>(schema, column);
            else if (type == typeof(DateTimeOffset)) Add<DateTimeOffset?>(schema, column);
            else throw Error(column.Name, $"Unsupported computed result type '{type.Name}'.");
        }
    }

    private void Add<T>(ISchemaDescriptorBuilder schema, ComputedColumn column)
    {
        if (schema is NamedSchemaDescriptorBuilder named)
        {
            named.WithComputedField<T>(column.NativeName, column.Inputs.Select(input => input.Field.Name).ToArray(),
                cells => ConvertResult<T>(column, Evaluate(column, cells)));
        }
        else
        {
            ((IndexedSchemaDescriptorBuilder)schema).WithComputedField<T>(column.NativeName,
                column.Inputs.Select(input => input.Field.Ordinal).ToArray(),
                cells => ConvertResult<T>(column, Evaluate(column, cells)));
        }
    }

    private object? Evaluate(ComputedColumn column, ComputedFieldInputs cells)
    {
        try
        {
            var record = new Dictionary<string, object?>(column.Inputs.Length, StringComparer.Ordinal);
            for (var index = 0; index < column.Inputs.Length; index++)
            {
                var input = column.Inputs[index];
                record.Add(input.Reference, ReadCell(cells, input.Field, index));
            }

            return column.Expression.Evaluate(record);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw Error(column.Name, "Expression evaluation failed for the current CSV row.", error);
        }
    }

    private T ConvertResult<T>(ComputedColumn column, object? result)
    {
        if (result is null or DBNull or Expressif.Values.Special.Null) return default!;
        if (result is T typed) return typed;
        try
        {
            return (T)ConvertNumeric(result, column.RuntimeType);
        }
        catch (Exception error) when (error is InvalidCastException or OverflowException)
        {
            throw Error(column.Name, $"Result of type '{result.GetType().Name}' is incompatible with '{column.RuntimeType.Name}'.", error);
        }
    }

    private object ReadCell(ComputedFieldInputs cells, SourceField input, int index)
    {
        // Text and date/time components are supplied as CSV text so expressions can specify their own temporal format.
        return Type.GetTypeCode(input.RuntimeType) switch
        {
            TypeCode.Boolean => Read<bool>(cells, input),
            TypeCode.Int32 => Read<int>(cells, input),
            TypeCode.Int64 => Read<long>(cells, input),
            TypeCode.Decimal => Read<decimal>(cells, input),
            TypeCode.Single => Read<float>(cells, input),
            TypeCode.Double => Read<double>(cells, input),
            TypeCode.DateTime => Read<DateTime>(cells, input),
            _ when input.RuntimeType == typeof(DateTimeOffset) => Read<DateTimeOffset>(cells, input),
            _ => cells[index].ToString()
        };
    }

    private T Read<T>(ComputedFieldInputs cells, SourceField input)
        => _named ? cells.GetFieldValue<T>(input.Name) : cells.GetFieldValue<T>(input.Ordinal);

    private ComputedColumn Compile(string property, string nativeName, Type type, string expression)
    {
        try
        {
            var syntax = ExpressionParser.Parse(expression);
            var references = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in Walk(syntax))
            {
                if (node is VariableSyntax)
                    throw Error(property, "Expressif CSV expressions cannot use external variables.");
                if (node is not RecordAccessSyntax access) continue;
                if (access.Fields is not [{ IsNamed: true, Name: { } reference }])
                    throw Error(property, "Expressif CSV expressions require static top-level field references.");
                references.Add(reference);
            }

            var inputs = references.Select(reference => new Input(reference, FindSource(reference, property))).ToArray();
            return new(property, nativeName, type, new ExpressionFactory().Create(syntax), inputs);
        }
        catch (Exception error) when (error is not (CsvProjectionException or OperationCanceledException))
        {
            throw Error(property, $"Invalid Expressif expression. {error.Message}", error);
        }
    }

    private SourceField FindSource(string name, string property)
    {
        var matches = _source.Where(input => input.Field.Name == name || input.Name == name).ToArray();
        if (matches is [var match] && (!_named || _source.Count(input => input.Name == match.Name) == 1))
            return match;
        throw Error(property, $"Source field '{name}' is {(matches.Length == 0 ? "unresolved" : "ambiguous")}.");
    }

    private CsvProjectionException Error(string property, string message, Exception? inner = null)
    {
        if (_externalReference is not null)
        {
            var field = _asset.Schema?.Fields.FirstOrDefault(field => field.Name == property);
            var target = field?.PhysicalName ?? property;
            var reference = _asset.Lineage.FirstOrDefault(lineage => string.Join(".", lineage.TargetPath) == target
                && FieldLineage.GetExpressifExpression(lineage.Logic) is not null)?.Sources[0].Reference ?? _externalReference;
            message = $"Source '{reference}': {message}";
        }
        return new(_asset.Id, property, message, inner);
    }

    private static Type ResolveType(RuntimeTypeMapper mapper, DataField field)
        => mapper.Resolve(field, TypeMappingOptions.LegacyCompatibility).RuntimeType ?? typeof(object);

    private static object ConvertNumeric(object result, Type target)
    {
        var targetCode = Type.GetTypeCode(target);
        if (IsNumeric(targetCode) && IsNumeric(Type.GetTypeCode(result.GetType())))
        {
            if (targetCode is not (TypeCode.Int32 or TypeCode.Int64))
                return Convert.ChangeType(result, target, CultureInfo.InvariantCulture);
            var number = Convert.ToDecimal(result, CultureInfo.InvariantCulture);
            if (number == decimal.Truncate(number))
                return Convert.ChangeType(result, target, CultureInfo.InvariantCulture);
        }

        throw new InvalidCastException();
    }

    private static bool IsNumeric(TypeCode code) => code is >= TypeCode.SByte and <= TypeCode.Decimal;

    private static IEnumerable<SyntaxNode> Walk(SyntaxNode node)
    {
        yield return node;
        foreach (var child in node.Children)
        {
            foreach (var descendant in Walk(child)) yield return descendant;
        }
    }

    private sealed record SourceField(DataField Field, int Ordinal, Type RuntimeType)
    {
        internal string Name => Field.PhysicalName ?? Field.Name;
    }

    private sealed record Input(string Reference, SourceField Field);
    private sealed record ComputedColumn(string Name, string NativeName, Type RuntimeType, IExpression Expression, Input[] Inputs);
}
