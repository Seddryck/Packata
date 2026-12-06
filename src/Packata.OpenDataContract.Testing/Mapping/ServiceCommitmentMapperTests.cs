using System.Globalization;
using Moq;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Storage;
using Packata.OpenDataContract.Mapping;
using Packata.OpenDataContract.Serialization.Yaml;

namespace Packata.OpenDataContract.Testing.Mapping;

public class ServiceCommitmentMapperTests
{
    private static MappingResult<Packata.Core.Contracts.DataContract> Map(params ServiceLevelAgreementProperty[] properties)
        => new OpenDataContractMapper().Map(new DataContract { Id = "test", SlaProperties = [.. properties] });

    private static ServiceLevelAgreementProperty Property(string name, object value, string? unit = null)
        => new() { Property = name, Value = value, Unit = unit };

    [TestCase("freshness")]
    [TestCase("latency")]
    [TestCase("frequency")]
    [TestCase("retention")]
    public void Equivalent_duration_units_produce_equal_values(string property)
    {
        var result = Map(Property(property, 120, "minutes"), Property(property, 2, "hours"), Property(property, 7200, "seconds"));
        var sla = result.RequireValue().Sla!;
        var commitments = property switch
        {
            "freshness" => sla.Freshness, "latency" => sla.Latency,
            "frequency" => sla.Frequency, _ => sla.Retention
        };
        Assert.Multiple(() =>
        {
            Assert.That(result.Diagnostics, Is.Empty);
            Assert.That(commitments.Select(item => item.Duration).Distinct().ToArray(), Has.Length.EqualTo(1));
            Assert.That(commitments[0].Duration, Is.EqualTo(new ContractDuration(0, TimeSpan.FromHours(2))));
        });
    }

    [TestCase("ms", 0.001)]
    [TestCase("s", 1)]
    [TestCase("min", 60)]
    [TestCase("h", 3600)]
    [TestCase("d", 86400)]
    [TestCase("wk", 604800)]
    [TestCase("mo", 2629800)]
    [TestCase("a", 31557600)]
    public void ProfileMapsAllStandardCodes(string code, double seconds)
    {
        var result = new OpenDataContractMapper(new() { EnableUcumUnits = true })
            .Map(new DataContract { Id = "test", SlaProperties = [Property("retention", 1, code)] });
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(result.RequireValue().Sla!.Retention.Single().Duration, Is.EqualTo(new ContractDuration(0, TimeSpan.FromSeconds(seconds))));
    }

    [TestCase("hours", "h", 1000)]
    [TestCase("week", "wk", 1000)]
    [TestCase("years", "a", 1000)]
    [TestCase("millisecond", "s", 1)]
    public void LegacyRoundTripAndExplicitNormalization(string alias, string standard, int expectedThousandths)
    {
        var source = new DataContract { Id = "test", SlaProperties = [Property("retention", 1, alias)] };
        var legacy = new OdcsMappingOptions { EnableUcumUnits = true, AllowLegacySlaUnits = true };
        var commitment = source.ToCanonicalContract(legacy).RequireValue().Sla!.Retention.Single();
        var original = commitment.ToOdcsDurationProperty("retention");
        var normalized = commitment.ToOdcsDurationProperty("retention", normalizeUnit: true);
        Assert.That(original.Unit, Is.EqualTo(alias));
        Assert.That(source.SlaProperties[0].Unit, Is.EqualTo(alias));
        Assert.That(normalized.Unit, Is.EqualTo(standard));
        Assert.That(normalized.Value, Is.EqualTo(expectedThousandths / 1000m));
        Assert.That((commitment with { DeclaredDuration = null }).ToOdcsDurationProperty("retention").Unit, Is.EqualTo(standard));
        Assert.That(new DataContract { Id = "test", SlaProperties = [normalized] }
            .ToCanonicalContract(new() { EnableUcumUnits = true }).RequireValue().Sla!.Retention.Single().Duration,
            Is.EqualTo(commitment.Duration));
        var strict = new OpenDataContractMapper(new() { EnableUcumUnits = true }).Map(source);
        Assert.That(strict.Diagnostics.Single().Code, Is.EqualTo("ODCS_SLA_UNIT_POLICY"));
        Assert.That(strict.Value!.Sla, Is.Null);
    }

    [TestCase("0.5", "mo", 1314900)]
    [TestCase("0.25", "a", 7889400)]
    [TestCase("250", "ms", 0.25)]
    public void FractionalDurationsRetainTheirNativeMagnitude(string value, string unit, double seconds)
    {
        var native = new DataContract { Id = "test", SlaProperties = [Property("retention", value, unit)] };
        var commitment = native.ToCanonicalContract(new() { EnableUcumUnits = true }).RequireValue().Sla!.Retention.Single();
        Assert.That(commitment.Duration, Is.EqualTo(new ContractDuration(0, TimeSpan.FromSeconds(seconds))));
        var projected = commitment.ToOdcsDurationProperty("retention");
        Assert.That(projected.Unit, Is.EqualTo(unit));
        Assert.That(projected.Value, Is.EqualTo(decimal.Parse(value, CultureInfo.InvariantCulture)));
    }

    [TestCase("0.00001", "ms", "precision")]
    [TestCase("1.00000000000000000000000000001", "mo", "exactly")]
    [TestCase("1000000", "a", "range")]
    public void UnrepresentableElapsedDurationsHaveDiagnostics(string value, string unit, string diagnostic)
    {
        var native = new DataContract { Id = "test", SlaProperties = [Property("retention", value, unit)] };
        var result = native.ToCanonicalContract(new() { EnableUcumUnits = true });
        Assert.That(result.Value!.Sla, Is.Null);
        Assert.That(result.Diagnostics.Single().Message, Does.Contain(diagnostic).IgnoreCase);
    }

    [Test]
    public void EquivalentUnitsAreCompatibleDespiteDifferentDeclarations()
    {
        Packata.Core.Contracts.DataContract Read(object value, string unit) =>
            new DataContract { Id = "test", SlaProperties = [Property("latency", value, unit)] }
                .ToCanonicalContract(new() { EnableUcumUnits = true }).RequireValue();
        Assert.That(ContractCompatibility.Compare(Read(250, "ms"), Read(0.25m, "s")).IsCompatible, Is.True);
        Assert.That(ContractCompatibility.Compare(Read(250, "ms"), Read(0.26m, "s")).Outcome, Is.EqualTo(CompatibilityOutcome.Unknown));
    }

    [TestCase(2027, 3, 3, 10, 30)]
    [TestCase(2028, 3, 2, 10, 30)]
    public void FixedMonthAddsTheSameElapsedTimeInLeapAndNonLeapYears(int year, int month, int day, int hour, int minute)
    {
        var native = new DataContract { Id = "test", SlaProperties = [Property("retention", 1, "mo")] };
        var duration = native.ToCanonicalContract(new() { EnableUcumUnits = true }).RequireValue().Sla!.Retention.Single().Duration;
        var reference = new DateTimeOffset(year, 2, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.That(reference + duration.Elapsed, Is.EqualTo(new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero)));
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Brussels");
        var beforeDst = new DateTimeOffset(year, 3, 15, 0, 0, 0, TimeSpan.Zero);
        Assert.That(TimeZoneInfo.ConvertTime(beforeDst + duration.Elapsed, zone) - TimeZoneInfo.ConvertTime(beforeDst, zone),
            Is.EqualTo(TimeSpan.FromSeconds(2629800)));
    }

    [Test]
    public void CalendarPeriodsCannotBeExportedAsFixedUnits()
    {
        var calendar = new DurationCommitment(new(12, TimeSpan.Zero), []);
        Assert.That(() => calendar.ToOdcsDurationProperty("retention"), Throws.ArgumentException);
    }

    [Test]
    public void Calendar_years_normalize_to_months_without_assuming_a_day_count()
    {
        var sla = Map(Property("retention", 2, "years"), Property("retention", 24, "months")).RequireValue().Sla!;
        Assert.That(sla.Retention.Select(item => item.Duration), Is.All.EqualTo(new ContractDuration(24, TimeSpan.Zero)));
    }

    [TestCase("generalAvailability")]
    [TestCase("endOfSupport")]
    [TestCase("endOfLife")]
    public void Lifecycle_offsets_normalize_to_the_same_utc_instant(string property)
    {
        Lifecycle Read(object value) => Map(Property(property, value)).RequireValue().Lifecycle!;
        Assert.That(Read("2028-01-01T01:00:00+01:00"), Is.EqualTo(Read("2028-01-01T00:00:00Z")));
        Assert.That(Read(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero)), Is.EqualTo(Read("2028-01-01")));
        Assert.That(Read(new DateOnly(2028, 1, 1)), Is.EqualTo(Read("2028-01-01")));
        Assert.That(Map(Property(property, "2028-01-01")).RequireValue().Sla, Is.Null);
    }

    [Test]
    public void Availability_preserves_multiple_windows_targets_and_scopes()
    {
        var first = Property("timeOfAvailability", "09:00-08:00");
        first.ValueExt = "10:00-08:00";
        first.Element = "orders.created_at, customers.id";
        var second = Property("timeOfAvailability", "17:00Z");
        var result = Map(first, second, Property("availability", "99.9", "%"));
        var availability = result.RequireValue().Sla!.Availability!;
        Assert.Multiple(() =>
        {
            Assert.That(result.Diagnostics, Is.Empty);
            Assert.That(availability.Windows, Has.Count.EqualTo(2));
            Assert.That(availability.Windows[0].Start, Is.EqualTo(new TimeOnly(17, 0)));
            Assert.That(availability.Windows[0].End, Is.EqualTo(new TimeOnly(18, 0)));
            Assert.That(availability.Windows[0].UtcOffset, Is.EqualTo(TimeSpan.Zero));
            Assert.That(availability.Windows[0].Start, Is.EqualTo(availability.Windows[1].Start));
            Assert.That(availability.Windows[0].Elements,
                Is.EqualTo(new[] { new ElementReference("orders", "created_at"), new ElementReference("customers", "id") }));
            Assert.That(availability.Target.Single().Percentage, Is.EqualTo(99.9m));
        });
    }

    [Test]
    public void Missing_commitments_remain_absent()
    {
        var empty = Map().RequireValue();
        var partial = Map(Property("latency", 0, "s")).RequireValue();
        Assert.Multiple(() =>
        {
            Assert.That(empty.Sla, Is.Null);
            Assert.That(empty.Lifecycle, Is.Null);
            Assert.That(partial.Sla!.Freshness, Is.Empty);
            Assert.That(partial.Sla.Availability, Is.Null);
            Assert.That(partial.Lifecycle, Is.Null);
        });
    }

    [TestCase("latency", "2", null)]
    [TestCase("latency", "2", "fortnights")]
    [TestCase("latency", "-1", "hours")]
    [TestCase("latency", "1e100", "hours")]
    [TestCase("retention", "0.5", "months")]
    [TestCase("availability", "101", null)]
    [TestCase("generalAvailability", "2028-01-01T01:00:00", null)]
    [TestCase("timeOfAvailability", "25:00Z", null)]
    public void Invalid_values_are_preserved_with_a_diagnostic(string name, string value, string? unit)
    {
        var source = Property(name, value, unit);
        var result = Map(source);
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccessful, Is.True);
            Assert.That(result.Diagnostics.Single().Code, Is.EqualTo("ODCS005"));
            Assert.That(result.Diagnostics.Single().SourcePath, Is.EqualTo("slaProperties/0"));
            Assert.That(result.Value!.Sla, Is.Null);
            Assert.That(result.Value.Lifecycle, Is.Null);
            Assert.That(result.Value.Extensions["odcs"]["slaProperties"], Is.EqualTo(new[] { source }));
        });
    }

    [Test]
    public void Unknown_properties_are_preserved_without_becoming_commitments()
    {
        var result = Map(Property("customMetric", 10));
        Assert.Multiple(() =>
        {
            Assert.That(result.RequireValue().Sla, Is.Null);
            Assert.That(result.Diagnostics.Single().Code, Is.EqualTo("ODCS004"));
            Assert.That(result.Value!.Extensions["odcs"]["slaProperties"], Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void Source_extensions_survive_alongside_unsupported_properties()
    {
        var source = new DataContract
        {
            Id = "test",
            Description = new Description
            {
                CustomProperties = [new CustomProperty { Property = "owner", Value = "sales" }]
            },
            SlaProperties = [Property("customMetric", 10)]
        };
        var contract = new OpenDataContractMapper().Map(source).RequireValue();
        Assert.Multiple(() =>
        {
            Assert.That(contract.Extensions["odcs"].ContainsKey("customProperties"), Is.True);
            Assert.That(contract.Extensions["odcs"].ContainsKey("slaProperties"), Is.True);
        });
    }

    [Test]
    public void Duplicate_milestones_and_extended_durations_are_not_silently_overwritten()
    {
        var duration = Property("frequency", 1, "d");
        duration.ValueExt = 2;
        var result = Map(Property("ga", "2028-01-01"), Property("ga", "2029-01-01"), duration);
        Assert.Multiple(() =>
        {
            Assert.That(result.Diagnostics, Has.Count.EqualTo(2));
            Assert.That(result.RequireValue().Lifecycle!.GeneralAvailability,
                Is.EqualTo(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero)));
            Assert.That(result.Value!.Sla, Is.Null);
        });
    }

    [TestCase("orders.event_ts, orders.loaded_at", null)]
    [TestCase("orders.event_ts", "orders.loaded_at")]
    public void LatencyOperandsRoundTripInYamlAndJson(string element, string? availability)
    {
        var source = new DataContract { Id = "orders", SlaProperties = [Property("latency", 30, "min")] };
        source.SlaProperties[0].Element = element;
        source.SlaProperties[0].AvailabilityElement = availability;
        var serializer = new DataContractSerializer();
        var yaml = serializer.Serialize(source);
        var tree = new YamlDotNet.Serialization.DeserializerBuilder().WithAttemptingUnquotedStringTypeDeserialization()
            .Build().Deserialize<object>(yaml);
        var json = new YamlDotNet.Serialization.SerializerBuilder().JsonCompatible().Build().Serialize(tree);

        foreach (var text in new[] { yaml, json })
        {
            using var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)));
            var native = serializer.Deserialize(reader, Mock.Of<IDocumentContainer>(), new StorageProvider());
            Assert.That(native.SlaProperties.Single().Element, Is.EqualTo(element));
            Assert.That(native.SlaProperties.Single().AvailabilityElement, Is.EqualTo(availability));
            Assert.That(native.SlaProperties.Single().Unit, Is.EqualTo("min"));
        }
    }

    [Test]
    public void Serialized_yaml_normalizes_under_a_non_english_culture()
    {
        const string yaml = """
            apiVersion: v3.2.0
            kind: DataContract
            id: sla
            slaDefaultElement: orders.created_at
            schema:
              - name: orders
            slaProperties:
              - property: latency
                value: 1.5
                unit: hours
              - property: generalAvailability
                value: 2028-01-01T01:00:00+01:00
              - property: timeOfAvailability
                value: 09:00-08:00
            """;
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-BE");
            using var reader = new StreamReader(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(yaml)));
            var source = new DataContractSerializer().Deserialize(reader, Mock.Of<IDocumentContainer>(), new StorageProvider());
            var result = new OpenDataContractMapper().Map(source);
            Assert.Multiple(() =>
            {
                Assert.That(result.Diagnostics, Is.Empty);
                Assert.That(result.RequireValue().Sla!.Latency.Single().Duration.Elapsed, Is.EqualTo(TimeSpan.FromMinutes(90)));
                Assert.That(result.Value!.Sla!.Latency.Single().Elements, Is.EqualTo(new[] { new ElementReference("orders", "created_at") }));
                Assert.That(result.Value.Lifecycle!.GeneralAvailability!.Value.Offset, Is.EqualTo(TimeSpan.Zero));
            });
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [TestCase("created_at", "orders", "created_at")]
    [TestCase("orders", "orders", null)]
    [TestCase("orders.address.city", "orders", "address.city")]
    [TestCase("schema/orders", "orders", null)]
    [TestCase("schema/orders/properties/created_at", "orders", "created_at")]
    [TestCase("schema/orders/properties/address/properties/city", "orders", "address.city")]
    public void Element_references_support_dataset_field_and_nested_paths(string element, string dataset, string? field)
    {
        var source = Property("latency", 1, "h");
        source.Element = element;
        var document = new DataContract { Id = "test", Schema = [new SchemaObject { Name = "orders" }], SlaProperties = [source] };
        var result = new OpenDataContractMapper().Map(document);
        Assert.That(result.RequireValue().Sla!.Latency.Single().Elements.Single(), Is.EqualTo(new ElementReference(dataset, field)));
    }

    [Test]
    public void Ambiguous_element_references_do_not_become_unscoped_commitments()
    {
        var source = Property("latency", 2, "h");
        source.Element = "created_at";
        var result = Map(source);
        Assert.Multiple(() =>
        {
            Assert.That(result.Diagnostics.Single().Code, Is.EqualTo("ODCS005"));
            Assert.That(result.RequireValue().Sla, Is.Null);
        });
    }

    [TestCase("generalAvailability", "2028-01-01T00:00:00.")]
    [TestCase("timeOfAvailability", "09:00:00.")]
    public void Long_malformed_times_are_preserved_with_a_diagnostic(string property, string prefix)
    {
        var source = Property(property, prefix + new string('1', 100_000) + "Z");
        var result = Map(source);
        Assert.Multiple(() =>
        {
            Assert.That(result.Diagnostics.Single().Code, Is.EqualTo("ODCS005"));
            Assert.That(result.RequireValue().Sla, Is.Null);
            Assert.That(result.Value!.Lifecycle, Is.Null);
            Assert.That(result.Value.Extensions["odcs"]["slaProperties"], Is.EqualTo(new[] { source }));
        });
    }

    [TestCase("schema/orders/properties")]
    [TestCase("schema/orders/fields/id")]
    [TestCase("schema/orders/properties/ ")]
    [TestCase("other/orders/properties/id")]
    [TestCase("orders..id")]
    public void Malformed_element_paths_are_not_partially_normalized(string element)
    {
        var source = Property("latency", 1, "h");
        source.Element = element;
        var result = Map(source);
        Assert.Multiple(() =>
        {
            Assert.That(result.Diagnostics.Single().Code, Is.EqualTo("ODCS005"));
            Assert.That(result.RequireValue().Sla, Is.Null);
        });
    }
}
