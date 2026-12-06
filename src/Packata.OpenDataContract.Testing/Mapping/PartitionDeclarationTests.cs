using Moq;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Storage;
using Packata.OpenDataContract.Mapping;
using Packata.OpenDataContract.Serialization.Yaml;
using Packata.OpenDataContract.ServerTypes;

namespace Packata.OpenDataContract.Testing.Mapping;

public class PartitionDeclarationTests
{
    [TestCase("hive", "", "", PartitionLayout.Hive, "country", "year")]
    [TestCase("positional", "partitionKeyPosition: 2", "partitionKeyPosition: 1", PartitionLayout.Positional, "year", "country")]
    public void Maps_named_hive_directories_independently_of_key_order_and_positional_directories_by_position(
        string layout, string countryPosition, string yearPosition, PartitionLayout expectedLayout, string firstKey, string secondKey)
    {
        var yaml = $$"""
            kind: DataContract
            apiVersion: v3.2.0
            id: orders
            servers:
              - server: files
                type: local
                path: data/
                format: csv
            schema:
              - name: orders
                physicalName: archived-orders
                customProperties:
                  - property: partitionLayout
                    value: {{layout}}
                properties:
                  - name: country
                    physicalName: country_code
                    logicalType: string
                    partitioned: true
                    {{countryPosition}}
                  - name: year
                    logicalType: integer
                    partitioned: true
                    {{yearPosition}}
                  - name: amount
                    logicalType: number
            """;
        using var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml)));
        var source = new DataContractSerializer().Deserialize(reader, Mock.Of<IDocumentContainer>(), new StorageProvider());
        var result = source.ToCanonicalContract();
        var contract = result.RequireValue();
        var asset = contract.Assets.Single();
        var binding = asset.EndpointBindings.Single();

        Assert.Multiple(() =>
        {
            Assert.That(result.Diagnostics, Is.Empty);
            Assert.That(asset.Schema!.PartitionKeys, Is.EqualTo(new[] { firstKey, secondKey }));
            Assert.That(asset.Schema.Fields.Select(field => field.Name), Is.EqualTo(new[] { "country", "year", "amount" }));
            Assert.That(asset.Schema.Fields[0].PhysicalName, Is.EqualTo("country_code"));
            Assert.That(asset.Schema.Fields[1].LogicalType, Is.EqualTo("integer"));
            Assert.That(binding.PartitionLayout, Is.EqualTo(expectedLayout));
            Assert.That(binding.EndpointId, Is.EqualTo("files/orders"));
            Assert.That(binding.AssetPath, Is.EqualTo("archived-orders"));
            Assert.That(((PathLocation)contract.Endpoints.Single().Location).Paths,
                Is.EqualTo(new[] { Path.Combine("data/", "archived-orders") }));
        });
    }

    [TestCase(null)]
    [TestCase("hive")]
    public void Keeps_unpositioned_keys_in_declaration_order_after_explicit_positions(string? layout)
    {
        var source = Orders(layout, Key("region"), Key("country", 3), Key("year", 2), Key("day", -1));
        var asset = source.ToCanonicalContract().RequireValue().Assets.Single();

        Assert.Multiple(() =>
        {
            Assert.That(asset.Schema!.PartitionKeys, Is.EqualTo(new[] { "year", "country", "region", "day" }));
            Assert.That(asset.EndpointBindings.Single().PartitionLayout, Is.EqualTo(layout is null ? null : PartitionLayout.Hive));
            Assert.That(asset.Schema.Fields[1].Extensions["odcs"]["partitionKeyPosition"], Is.EqualTo(3));
        });
    }

    [Test]
    public void Unpartitioned_contract_has_empty_keys_and_unspecified_layout()
    {
        var asset = Orders(null, new SchemaProperty { Name = "amount", Partitioned = false, PartitionKeyPosition = -1 })
            .ToCanonicalContract().RequireValue().Assets.Single();

        Assert.That(asset.Schema!.PartitionKeys, Is.Empty);
        Assert.That(asset.EndpointBindings.Single().PartitionLayout, Is.Null);
    }

    [Test]
    public void Schema_layout_applies_only_to_that_assets_binding_on_a_shared_endpoint()
    {
        var source = Orders("hive", Key("year"));
        source.Schema.Add(new SchemaObject { Name = "customers", Properties = [Key("year")] });
        var assets = source.ToCanonicalContract().RequireValue().Assets;
        var orders = assets[0].EndpointBindings.Single();
        var customers = assets[1].EndpointBindings.Single();

        Assert.Multiple(() =>
        {
            Assert.That(orders.EndpointId, Is.EqualTo(customers.EndpointId));
            Assert.That(orders.PartitionLayout, Is.EqualTo(PartitionLayout.Hive));
            Assert.That(customers.PartitionLayout, Is.Null);
        });
    }

    [TestCase(null, 1)]
    [TestCase(-1, 1)]
    [TestCase(0, 1)]
    [TestCase(1, 1)]
    [TestCase(1, 3)]
    public void Invalid_positional_order_keeps_membership_and_reports_layout_error(int? first, int second)
    {
        var result = Orders("positional", Key("country", first), Key("year", second)).ToCanonicalContract();
        var asset = result.Value!.Assets.Single();

        Assert.Multiple(() =>
        {
            Assert.That(result.Diagnostics, Has.Some.Matches<MappingDiagnostic>(diagnostic =>
                diagnostic is { Code: "ODCS_PARTITION", Severity: MappingSeverity.Error,
                    SourcePath: "schema/orders/customProperties/0/value" }));
            Assert.That(asset.Schema!.PartitionKeys, Is.EquivalentTo(new[] { "country", "year" }));
            Assert.That(asset.EndpointBindings.Single().PartitionLayout, Is.Null);
        });
    }

    [Test]
    public void Reports_conflicting_positions_even_without_positional_layout()
    {
        var result = Orders("hive", Key("country", 1), Key("year", 1),
            new SchemaProperty { Name = "amount", PartitionKeyPosition = 3 }).ToCanonicalContract();

        Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.SourcePath), Is.EqualTo(new[]
        {
            "schema/orders/properties/country/partitionKeyPosition",
            "schema/orders/properties/year/partitionKeyPosition",
            "schema/orders/properties/amount/partitionKeyPosition"
        }));
        Assert.That(result.Value!.Assets.Single().Schema!.PartitionKeys, Is.EqualTo(new[] { "country", "year" }));
    }

    [TestCase("unknown", true, null, "must be 'hive' or 'positional'")]
    [TestCase("hive", false, null, "requires at least one row field")]
    [TestCase("hive", true, "positional", "only once")]
    public void Rejects_unsupported_or_conflicting_layouts(string layout, bool partitioned, string? duplicate, string message)
    {
        var source = Orders(layout, new SchemaProperty { Name = "country", Partitioned = partitioned });
        if (duplicate is not null)
            source.Schema[0].CustomProperties.Add(new CustomProperty { Property = "partitionLayout", Value = duplicate });
        var result = source.ToCanonicalContract();

        Assert.That(result.Diagnostics.Single().Message, Does.Contain(message));
        Assert.That(result.Value!.Assets.Single().EndpointBindings.Single().PartitionLayout, Is.Null);
    }

    [TestCase(0)]
    [TestCase(2)]
    public void Unresolved_binding_retains_source_layout_and_keys(int serverCount)
    {
        var source = Orders("hive", Key("year"));
        source.Servers = [.. Enumerable.Range(0, serverCount).Select(index => Server($"copy{index}"))];
        var result = source.ToCanonicalContract();
        var asset = result.RequireValue().Assets.Single();
        var original = (Dictionary<string, object?>[])asset.Extensions["odcs"]["customProperties"]!;

        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Endpoints, Has.Count.EqualTo(serverCount));
            Assert.That(asset.EndpointBindings, Is.Empty);
            Assert.That(asset.Schema!.PartitionKeys, Is.EqualTo(new[] { "year" }));
            Assert.That(original.Single()["value"], Is.EqualTo("hive"));
            Assert.That(result.Diagnostics.Single(diagnostic => diagnostic.Code == "ODCS_PARTITION").Message,
                Does.Contain("Configure a server"));
        });
    }

    private static SchemaProperty Key(string name, int? position = null) =>
        new() { Name = name, Partitioned = true, PartitionKeyPosition = position };

    private static LocalFilesServer Server(string name) =>
        new() { Server = name, Type = "local", Path = "orders.csv", Format = "csv" };

    private static DataContract Orders(string? layout, params SchemaProperty[] properties) =>
        new()
        {
            Id = "orders",
            Servers = [Server("files")],
            Schema =
            [
                new SchemaObject
                {
                    Name = "orders",
                    Properties = [.. properties],
                    CustomProperties = layout is null ? [] : [new CustomProperty { Property = "partitionLayout", Value = layout }]
                }
            ]
        };
}
