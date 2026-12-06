using NUnit.Framework;
using Packata.Application.Generation;
using Packata.Core.Provisioning;

namespace Packata.Application.Testing;

public sealed class PartitionDdlGenerationTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task OdcsJsonAndYamlPreserveSourcePositionsWithoutInferringDdl(bool json)
    {
        var document = ContractDocument.Parse(json ? OdcsJson : OdcsYaml);
        var contract = document.Map().RequireValue();
        var fields = contract.Assets.Single().Schema!.Fields;
        Assert.That(fields.Select(field => field.PartitionKey?.Position), Is.EqualTo(new int?[] { 2, 1 }));
        Assert.That(fields[1].Name, Is.EqualTo("day"));
        Assert.That(fields[1].PhysicalName, Is.EqualTo("sale_date"));

        var service = new SchemaGenerationService();
        var options = new GenerationOptions(Target: "ddl", Dialect: "postgresql");
        var unpartitioned = await service.GenerateAsync(document, options);
        var partitioned = await service.GenerateAsync(document,
            options with { DdlOptions = new() { PartitionPolicy = DayPolicy(["day", "tenant"]) } });

        Assert.That(unpartitioned.IsSuccessful, Is.True, string.Join("; ", unpartitioned.Diagnostics));
        Assert.That(unpartitioned.Content, Does.Not.Contain("PARTITION"));
        Assert.That(partitioned.IsSuccessful, Is.True, string.Join("; ", partitioned.Diagnostics));
        Assert.That(partitioned.Content, Does.Contain("PARTITION BY RANGE (\"sale_date\", \"tenant_id\")"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ConflictingOdcsPositionsProduceLocatedDiagnosticsAndNoSql(bool json)
    {
        var input = json
            ? OdcsJson.Replace("\"partitionKeyPosition\":2", "\"partitionKeyPosition\":1", StringComparison.Ordinal)
            : OdcsYaml.Replace("partitionKeyPosition: 2", "partitionKeyPosition: 1", StringComparison.Ordinal);
        var options = new GenerationOptions(Target: "ddl", Dialect: "postgresql",
            DdlOptions: new() { PartitionPolicy = DayPolicy(["day", "tenant"]) });
        var result = await new SchemaGenerationService().GenerateAsync(input, options);

        Assert.That(result.Content, Is.Null);
        Assert.That(result.Diagnostics.Any(item => item.Severity == "Error"
            && item.SourcePath.EndsWith("partitionKeyPosition", StringComparison.Ordinal)), Is.True,
            string.Join("; ", result.Diagnostics));
    }

    [Test]
    public async Task DataPackageMultiFilePathsStayUnpartitionedUnlessExplicitlySelected()
    {
        const string input = """
            {"resources":[{"name":"sales","path":["sales-2026-01.csv","sales-2026-02.csv"],
                "schema":{"fields":[{"name":"day","type":"date"}]}}]}
            """;
        var service = new SchemaGenerationService();
        var options = new GenerationOptions(Target: "ddl", Dialect: "postgresql");
        var unpartitioned = await service.GenerateAsync(input, options);
        var partitioned = await service.GenerateAsync(input,
            options with { DdlOptions = new() { PartitionPolicy = DayPolicy(["day"]) } });

        Assert.That(unpartitioned.IsSuccessful, Is.True, string.Join("; ", unpartitioned.Diagnostics));
        Assert.That(unpartitioned.Content, Does.Not.Contain("PARTITION"));
        Assert.That(partitioned.IsSuccessful, Is.True, string.Join("; ", partitioned.Diagnostics));
        Assert.That(partitioned.Content, Does.Contain("PARTITION BY RANGE (\"day\")"));
    }

    private static RelationalPartitionPolicy DayPolicy(string[] keys)
    {
        RelationalPartitionValue[] Boundary(string date) => keys.Length == 1
            ? [new("date", date)] : [new("date", date), new("minimum")];
        return new(1, "sales", "postgresql", 17, "range", keys,
            [new("daily", "reporting", "range", Boundary("2026-01-01"), Boundary("2026-01-02"))]) { Schema = "reporting" };
    }

    private const string OdcsJson = """
        {"apiVersion":"v3.2.0","kind":"DataContract","id":"sales","version":"1.0.0","status":"active","schema":[
          {"name":"sales","physicalType":"table","logicalType":"object","properties":[
            {"name":"tenant","physicalName":"tenant_id","physicalType":"integer","logicalType":"integer","partitioned":true,"partitionKeyPosition":2},
            {"name":"day","physicalName":"sale_date","physicalType":"date","logicalType":"date","partitioned":true,"partitionKeyPosition":1}
          ]}
        ]}
        """;

    private const string OdcsYaml = """
        apiVersion: v3.2.0
        kind: DataContract
        id: sales
        version: 1.0.0
        status: active
        schema:
          - name: sales
            physicalType: table
            logicalType: object
            properties:
              - {name: tenant, physicalName: tenant_id, physicalType: integer, logicalType: integer, partitioned: true, partitionKeyPosition: 2}
              - {name: day, physicalName: sale_date, physicalType: date, logicalType: date, partitioned: true, partitionKeyPosition: 1}
        """;
}
