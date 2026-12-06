using NUnit.Framework;
using Packata.Application.Validation;
using Packata.Core.Contracts;
using Packata.Core.Execution;

namespace Packata.Application.Testing;

public sealed class OdcsSchemaRevisionTests
{
    private const string Initial = "v3.2.0-20260908";
    private const string October = "v3.2.0-20261029";
    private const string November = "v3.2.0-20261117";

    [Test]
    public void OctoberAllowsManyExpectationsAndEvaluationRequiresEach()
    {
        var text = Document(
            """{"name":"orders","quality":[{"type":"library","metric":"rowCount","mustBeGreaterThan":1,"mustBeLessThan":3}]}""");
        var old = Validate(text, Initial);
        var latest = Validate(text, October);
        var automatic = Validate(text, null);
        Assert.That(old.Valid, Is.False);
        Assert.That(old.SchemaRevision!.Id, Is.EqualTo(Initial));
        Assert.That(old.OfficialSchemaValid, Is.False);
        Assert.That(latest.Valid, Is.True, string.Join(", ", latest.Diagnostics));
        Assert.That(latest.OfficialSchemaValid, Is.True);
        Assert.That(automatic.SchemaRevision!.Id, Is.EqualTo(November));
        Assert.That(automatic.SchemaRevision!.Sha256, Is.EqualTo("16ebaf8e8e295ed82044d11305396dbf8e09f04ce2fd3f57a8fe2d54becba601"));
        var rule = ContractDocument.Parse(text).Map().RequireValue().Assets.Single().QualityRules.Single();
        Assert.That(rule.Expectations.Select(item => item.Operator), Is.EquivalentTo(new[] { ExpectationOperator.Greater, ExpectationOperator.Less }));
        var assertion = new ExpectationAssertionPlan(rule.Expectations);
        Assert.That(assertion.Evaluate(QualityValue.From(1)), Is.EqualTo(RuleOutcome.Failed));
        Assert.That(assertion.Evaluate(QualityValue.From(2)), Is.EqualTo(RuleOutcome.Passed));
        Assert.That(assertion.Evaluate(QualityValue.From(3)), Is.EqualTo(RuleOutcome.Failed));
    }

    [Test]
    public void ExactSchemaSelectionUsesOfficialTagAssertions()
    {
        var text = Document("""{"name":"orders","tags":[{"pii":true}]}""");
        var defaultReport = Validate(text, null);
        Assert.That(defaultReport.Valid, Is.True);
        Assert.That(defaultReport.OfficialSchemaValid, Is.False);
        var exact = Validate(text, October);
        Assert.That(exact.Valid, Is.False);
        Assert.That(exact.Profile, Is.EqualTo(exact.BaseProfile));
        Assert.That(exact.OfficialSchemaValid, Is.False);
    }

    [Test]
    public void DiscoveryListsAllBundledSnapshots()
    {
        Assert.That(DescriptorProfiles.OdcsSchemaRevisions, Is.EqualTo(new[] { "v3.2.0-20260828", Initial, October, November }));
        var text = Document("""{"name":"orders","properties":[{"name":"id","relationships":[{"to":"orders.id","type":"association"}]}]}""");
        Assert.That(Validate(text, Initial).OfficialSchemaValid, Is.False);
        Assert.That(Validate(text, October).OfficialSchemaValid, Is.False);
        var unknown = Validate(text, "v3.2.0-20261118");
        Assert.That(unknown.SchemaRevision, Is.Null);
        Assert.That(unknown.Diagnostics.Single().Message, Does.Contain("Unknown bundled"));
    }

    [Test]
    public void ExactSelectionRequiresSchemaLayerAndMatchingOdcsVersion()
    {
        var text = Document("""{"name":"orders"}""");
        var semantic = Validate(text, Initial, layers: ValidationLayers.Semantic);
        Assert.That(semantic.Diagnostics.Single().Message, Does.Contain("requires schema validation"));
        var mismatch = Validate(text.Replace("v3.2.0", "v3.1.0"), Initial);
        Assert.That(mismatch.Diagnostics.Single().Message, Does.Contain("requires apiVersion 'v3.2.0'"));
        var package = Validate("""{"name":"package","resources":[]}""", Initial);
        Assert.That(package.Diagnostics.Single().Message, Does.Contain("only for ODCS"));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void ExactRevisionsComposeWithExtensionsAndLegacyPolicy(bool spatial, bool units)
    {
        var options = ContractMappingOptions.Default;
        if (spatial) options = options.WithSpatialTypes();
        if (units) options = options.WithUcumUnits(sla => sla.AllowLegacyUnits());
        var fields = spatial ? """{"name":"location","logicalType":"geography","logicalTypeOptions":{"crs":"OGC:CRS84"}},""" : "";
        fields += units ? """{"name":"energy","logicalType":"number","unit":"kW.h"}""" : """{"name":"energy","logicalType":"number"}""";
        var text = Document($$"""{"name":"orders","properties":[{{fields}}]}""", sla: """
            "slaProperties":[{"property":"latency","value":2,"unit":"hours"}],
            """);
        foreach (var revision in DescriptorProfiles.OdcsSchemaSnapshots)
        {
            var report = Validate(text, revision.Id, options, DescriptorValidation.DefaultLayers);
            Assert.That(report.Valid, Is.True, string.Join(", ", report.Diagnostics));
            Assert.That(report.SchemaRevision, Is.EqualTo(revision));
            Assert.That(report.BaseProfile!.Uri, Is.EqualTo(revision.SourceUrl));
            Assert.That(report.Extensions.Count, Is.EqualTo((spatial ? 1 : 0) + (units ? 1 : 0)));
            Assert.That(report.AllowLegacySlaUnits, Is.EqualTo(units ? true : (bool?)null));
            Assert.That(report.OfficialSchemaValid, Is.EqualTo(!spatial && !units));
        }
    }

    private static DescriptorValidationReport Validate(string text, string? revision, ContractMappingOptions? options = null,
        ValidationLayers layers = ValidationLayers.Schema)
        => DescriptorValidation.Validate(text, "auto", layers, null, default, options ?? ContractMappingOptions.Default, revision);

    private static string Document(string asset, string sla = "") => $$"""
        {"apiVersion":"v3.2.0","kind":"DataContract","id":"contract","version":"1.0.0","status":"draft",
         {{sla}}"schema":[{{asset}}]}
        """;
}
