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

    [TestCase("https://user%40example:synthetic%21@example.org/path")]
    [TestCase("https://example.org/path?version=1&X-Amz-Signature=synthetic")]
    [TestCase("https://example.org/path?%74oken=synthetic")]
    [TestCase("https://example.org/path#access_token=synthetic")]
    [TestCase("https://example.org/path?redirect=https%3A%2F%2Fsynthetic%40host")]
    public void Unsafe_producer_never_reaches_event_or_facet(string value)
    {
        AssertRejected(PublicOptions with { Producer = new Uri(value) });
    }

    [TestCase("postgres://user:synthetic@host:5432/db")]
    [TestCase("postgres://host/db?password=synthetic")]
    [TestCase("https://example.org/path?sv=1&sig=synthetic")]
    [TestCase("https://example.org/path?X-Goog-Signature=synthetic")]
    [TestCase("Server=host;User ID=synthetic;Password=synthetic")]
    [TestCase("Server=synthetic;Database=raw")]
    [TestCase("https:/synthetic")]
    [TestCase("https://example.org/?api[key]=synthetic")]
    [TestCase("AccountName=host;AccountKey=synthetic")]
    [TestCase("Authorization: Bearer synthetic")]
    [TestCase("Basic synthetic")]
    [TestCase("https://[synthetic")]
    [TestCase("https://host:synthetic/path")]
    public void Rejects_unsafe_public_identities(string value)
    {
        AssertRejected(PublicOptions with { Job = new(value, "job") });
        AssertRejected(PublicOptions with { Output = new("public", value) });
        AssertRejected(PublicOptions with { ResolveSource = _ => new(value, "input") });
        AssertRejected(PublicOptions with { ResolveSource = _ => new("public", value) });
    }

    [Test]
    public void Raw_source_references_asset_ids_and_callback_failures_are_private()
    {
        AssertRejected(PublicOptions with { ResolveSource = _ => throw new InvalidOperationException("synthetic") });
        AssertRejected(PublicOptions with { ResolveSource = _ => null });
        AssertRejected(PublicOptions with { ResolveSource = source => new("public", source.Reference) });
    }

    [Test]
    public void Unsafe_field_identifiers_abort_export()
    {
        var asset = Asset();
        var lineage = asset.Lineage.Single();
        var unsafeField = "password=synthetic";
        var source = lineage.Sources.Single() with { Fields = [unsafeField] };
        foreach (var item in new[] { lineage with { TargetPath = [unsafeField] }, lineage with { Sources = [source] } })
        {
            var result = OpenLineageExporter.Export(asset with { Lineage = [item] }, PublicOptions);
            Assert.That(result.Value, Is.Null);
            Assert.That(result.Diagnostics.Single().ToString(), Does.Not.Contain("synthetic"));
        }
    }

    [TestCase("https://example.org/callback?code=synthetic")]
    [TestCase("https://example.org/api?api[key]=synthetic")]
    [TestCase("Fetch https://example.org/a?sig=synthetic")]
    [TestCase("Server=localhost;Pwd=synthetic")]
    [TestCase("Authorization: Bearer synthetic")]
    [TestCase("{\"api_key\":\"synthetic\"}")]
    public void Redacts_the_entire_optional_payload_without_changing_the_descriptor(string payload)
    {
        foreach (var description in new[] { payload, null })
        {
            var asset = Asset(payload, description);
            var json = OpenLineageExporter.Export(asset, PublicOptions).RequireValue().ToJsonString();
            Assert.That(json, Does.Contain("[redacted]").And.Not.Contain("synthetic"));
            Assert.That(asset.Lineage.Single().Logic, Is.EqualTo(payload));
            Assert.That(asset.Lineage.Single().Description, Is.EqualTo(description));
        }
    }

    [Test]
    public void Safe_uris_fields_and_expressions_keep_their_identity()
    {
        const string input = "postgres://[2001:db8::1]:5432/db?schema=raw&version=2";
        const string output = "postgres://[2001:db8::1]:5433/db?schema=raw&version=2";
        const string producer = "https://[2001:db8::1]:8443/export?v=2";
        const string expression = "token_count + password_length";
        var options = PublicOptions with
        {
            Producer = new(producer), Output = new(output, "target"), ResolveSource = _ => new(input, "source"),
        };
        var json = OpenLineageExporter.Export(Asset(expression), options).RequireValue();
        Assert.That(json["producer"]!.GetValue<string>(), Is.EqualTo(producer));
        Assert.That(json["inputs"]![0]!["namespace"]!.GetValue<string>(), Is.EqualTo(input));
        Assert.That(json["outputs"]![0]!["namespace"]!.GetValue<string>(), Is.EqualTo(output));
        var facet = json["outputs"]![0]!["facets"]!["columnLineage"]!;
        Assert.That(facet["_producer"]!.GetValue<string>(), Is.EqualTo(producer));
        var field = facet["fields"]!["password_length"]!["inputFields"]![0]!;
        Assert.That(field["field"]!.GetValue<string>(), Is.EqualTo("token_count"));
        Assert.That(field["transformations"]![0]!["description"]!.GetValue<string>(), Is.EqualTo(expression));
        Assert.That(json.ToJsonString(), Does.Not.Contain("synthetic"));
    }

    private static OpenLineageExportOptions PublicOptions => Options with { ResolveSource = _ => new("public", "input") };

    private static Core.Contracts.DataAsset Asset(string logic = "quantity", string? description = null)
    {
        var asset = new OpenDataContractMapper().Map(Contract("quantity")).RequireValue().Assets[1];
        return asset with
        {
            Id = "synthetic",
            Extensions = Core.Contracts.ExtensionMetadata.For("repository", new Dictionary<string, object?>
            {
                ["url"] = "https://synthetic@host", ["password"] = "synthetic",
            }),
            Lineage = [new(["password_length"], [new("https://example.org/?sig=synthetic", null, ["token_count"])], logic, description)],
        };
    }

    private static void AssertRejected(OpenLineageExportOptions options)
    {
        var result = OpenLineageExporter.Export(Asset(), options);
        Assert.That(result.Value, Is.Null);
        Assert.That(result.Diagnostics, Is.Not.Empty);
        Assert.That(System.Text.Json.JsonSerializer.Serialize(result.Diagnostics), Does.Not.Contain("synthetic"));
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
