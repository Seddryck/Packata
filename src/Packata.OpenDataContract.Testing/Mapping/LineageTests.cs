using NUnit.Framework;
using Packata.OpenDataContract.Mapping;
using Packata.OpenLineage;

namespace Packata.OpenDataContract.Testing.Mapping;

public sealed class LineageTests
{
    [Test]
    public void Arithmetic_derivation_exports_both_physical_source_columns()
    {
        var mapped = new OpenDataContractMapper().Map(Contract("quantity * unit_price"));
        Assert.That(mapped.Diagnostics, Is.Empty);
        var target = mapped.RequireValue().Assets.Single(asset => asset.Id == "prices");
        var lineage = target.Lineage.Single();
        Assert.That(lineage.Logic, Is.EqualTo("quantity * unit_price"));
        Assert.That(lineage.Sources.Single().AssetId, Is.EqualTo("order_lines"));
        Assert.That(lineage.Sources.Single().Fields, Is.EqualTo(new[] { "qty", "unit_price" }));

        var result = OpenLineageExporter.Export(target, Options);
        Assert.That(result.IsSuccessful, Is.True);
        var json = result.RequireValue();
        Assert.That(json["run"], Is.Null);
        Assert.That(json["eventType"], Is.Null);
        Assert.That(json["inputs"]![0]!["name"]!.GetValue<string>(), Is.EqualTo("commerce.raw.order_lines"));
        var fields = json["outputs"]![0]!["facets"]!["columnLineage"]!["fields"]!["total_price"]!["inputFields"]!.AsArray();
        Assert.That(fields.Select(field => field!["field"]!.GetValue<string>()), Is.EqualTo(new[] { "qty", "unit_price" }));
        foreach (var field in fields)
        {
            var transformation = field!["transformations"]![0]!;
            Assert.That(transformation["type"]!.GetValue<string>(), Is.EqualTo("DIRECT"));
            Assert.That(transformation["subtype"]!.GetValue<string>(), Is.EqualTo("TRANSFORMATION"));
            Assert.That(transformation["description"]!.GetValue<string>(), Is.EqualTo("Multiply quantity by unit price."));
        }
    }

    [TestCase("quantity * missing_field")]
    [TestCase("SELECT quantity FROM order_lines")]
    public void Unresolved_expression_preserves_dataset_lineage_without_guessing_columns(string expression)
    {
        var mapped = new OpenDataContractMapper().Map(Contract(expression));
        Assert.That(mapped.Diagnostics.Select(diagnostic => diagnostic.Code), Is.EqualTo(new[] { "ODCS009" }));
        var target = mapped.RequireValue().Assets.Single(asset => asset.Id == "prices");
        Assert.That(target.Lineage.Single().Logic, Is.EqualTo(expression));
        Assert.That(target.Lineage.Single().Sources.Single().Fields, Is.Empty);

        var json = OpenLineageExporter.Export(target, Options).RequireValue();
        Assert.That(json["inputs"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(json["outputs"]![0]!["facets"], Is.Null);
    }

    [Test]
    public void Ambiguous_columns_are_not_inferred()
    {
        var contract = Contract("quantity * unit_price");
        contract.Schema.Add(new SchemaObject { Name = "archived_orders", Properties = [new() { Name = "quantity" }] });
        contract.Schema[1].Properties[0].TransformSourceObjects!.Add("archived_orders");
        var mapped = new OpenDataContractMapper().Map(contract);
        Assert.That(mapped.Diagnostics.Select(diagnostic => diagnostic.Code), Is.EqualTo(new[] { "ODCS009" }));
        Assert.That(mapped.RequireValue().Assets[1].Lineage.Single().Sources.SelectMany(source => source.Fields), Is.Empty);
    }

    [TestCase("température", "température")]
    [TestCase("énergie", "énergie")]
    [TestCase("ΔP", "ΔP")]
    [TestCase("温度", "温度")]
    [TestCase("e\u0301nergie", "e\u0301nergie")]
    [TestCase("𐐀𐐨٢", "𐐀𐐨٢")]
    [TestCase("_温度", "_温度")]
    [TestCase("température", "測定値")]
    public void Unicode_identity_preserves_exact_source_names(string logical, string physical)
    {
        foreach (var identifier in new[] { logical, physical })
        {
            var logic = $"  {identifier}  ";
            var contract = Contract(logic);
            contract.Schema[0].Properties = [new() { Name = logical, PhysicalName = physical }];
            var mapped = new OpenDataContractMapper().Map(contract);
            Assert.That(mapped.Diagnostics, Is.Empty);
            var target = mapped.RequireValue().Assets.Single(asset => asset.Id == "prices");
            var lineage = target.Lineage.Single();
            Assert.That(lineage.IsIdentity, Is.True);
            Assert.That(lineage.Logic, Is.EqualTo(logic));
            Assert.That(lineage.Sources.Single().Fields, Is.EqualTo(new[] { physical }));

            var json = OpenLineageExporter.Export(target, Options).RequireValue();
            var fields = json["outputs"]![0]!["facets"]!["columnLineage"]!["fields"]!["total_price"]!["inputFields"]!.AsArray();
            Assert.That(fields.Select(field => field!["field"]!.GetValue<string>()), Is.EqualTo(new[] { physical }));
        }
    }

    [Test]
    public void Mixed_arithmetic_uses_whole_identifiers_and_skips_numeric_literals()
    {
        var contract = Contract("température * 12.5 + ΔP / quantity - 温度");
        contract.Schema[0].Properties.Add(new() { Name = "température", PhysicalName = "測定値" });
        contract.Schema[0].Properties.Add(new() { Name = "ΔP" });
        contract.Schema[0].Properties.Add(new() { Name = "温度" });
        contract.Schema[0].Properties.Add(new() { Name = "P" });
        var mapped = new OpenDataContractMapper().Map(contract);
        Assert.That(mapped.Diagnostics, Is.Empty);
        var lineage = mapped.RequireValue().Assets[1].Lineage.Single();
        Assert.That(lineage.IsIdentity, Is.False);
        Assert.That(lineage.Sources.Single().Fields, Is.EqualTo(new[] { "測定値", "ΔP", "qty", "温度" }));
    }

    [TestCase("e\u0301nergie")]
    [TestCase("Énergie")]
    [TestCase("énergie +")]
    [TestCase("énergie 2")]
    [TestCase("énergie + 1e3")]
    [TestCase("énergie + 1e-3")]
    [TestCase("énergie + 1.")]
    [TestCase("énergie.ΔP")]
    [TestCase("SUM(énergie)")]
    [TestCase("énergie + \u0301ΔP")]
    [TestCase("énergie + ٢ΔP")]
    [TestCase("énergie + ΔP!")]
    [TestCase("calculate énergie")]
    public void Unsupported_unicode_expressions_are_unresolved(string logic)
    {
        var contract = Contract(logic);
        contract.Schema[0].Properties = [new() { Name = "énergie" }, new() { Name = "ΔP" }, new() { Name = "e3" }];
        var mapped = new OpenDataContractMapper().Map(contract);
        Assert.That(mapped.Diagnostics.Select(diagnostic => diagnostic.Code), Is.EqualTo(new[] { "ODCS009" }));
        var lineage = mapped.RequireValue().Assets[1].Lineage.Single();
        Assert.That(lineage.Logic, Is.EqualTo(logic));
        Assert.That(lineage.IsIdentity, Is.False);
        Assert.That(lineage.Sources.Single().Fields, Is.Empty);
    }

    [Test]
    public void Ambiguous_unicode_logical_and_physical_names_are_unresolved()
    {
        var contract = Contract("温度");
        contract.Schema[0].Properties = [new() { Name = "温度" }, new() { Name = "temperature", PhysicalName = "温度" }];
        var mapped = new OpenDataContractMapper().Map(contract);
        Assert.That(mapped.Diagnostics.Select(diagnostic => diagnostic.Code), Is.EqualTo(new[] { "ODCS009" }));
        Assert.That(mapped.RequireValue().Assets[1].Lineage.Single().Sources.Single().Fields, Is.Empty);
    }

    private static OpenLineageExportOptions Options => new(
        new("commerce-prod", "build_prices"),
        new("postgres://warehouse.example.com:5432", "commerce.analytics.prices"),
        new Uri("https://example.com/odcs-exporter"),
        DateTimeOffset.UnixEpoch,
        source => source.Reference == "order_lines"
            ? new("postgres://warehouse.example.com:5432", "commerce.raw.order_lines")
            : null);

    private static DataContract Contract(string logic) => new()
    {
        Id = "commerce",
        Schema =
        [
            new()
            {
                Name = "order_lines",
                Properties = [new() { Name = "quantity", PhysicalName = "qty" }, new() { Name = "unit_price" }],
            },
            new()
            {
                Name = "prices",
                Properties =
                [
                    new()
                    {
                        Name = "total_price",
                        TransformSourceObjects = ["order_lines"],
                        TransformLogic = logic,
                        TransformDescription = "Multiply quantity by unit price.",
                    },
                ],
            },
        ],
    };
}
