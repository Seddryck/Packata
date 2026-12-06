using System.Data.Common;
using DubUrl;
using DubUrl.Conversion;
using DubUrl.Mapping;
using DubUrl.Provider.PostgreSql.Sql;
using Moq;
using Npgsql;
using NUnit.Framework;
using Packata.Core.Contracts;
using Packata.Core.Provisioning;
using Packata.Provisioners.Database;

namespace Packata.Provisioners.Testing.Database;

public sealed class RelationalPartitionPolicyTests
{
    private static readonly DataField Day = new("day", "date", "date", PhysicalName: "Sale Day")
    { PartitionKey = new(true, 1, "schema/sales/properties/day") };
    private static readonly DataField Tenant = new("tenant", "integer", "integer", PhysicalName: "Tenant Id")
    { PartitionKey = new(true, null, "schema/sales/properties/tenant") };

    [Test]
    public void UsesCanonicalOrderPhysicalNamesAndProviderBoundaries()
    {
        var contract = Contract();
        var planner = Planner();
        var metadataOnly = planner.PlanSchema(contract);
        var plan = planner.PlanSchema(contract, Options(Policy() with { DropIfExists = true }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadataOnly.Script, Does.Not.Contain("PARTITION"));
            Assert.That(metadataOnly.Commands, Is.Null);
            Assert.That(plan.Diagnostics, Is.Empty);
            Assert.That(plan.Script, Does.Contain("PARTITION BY RANGE (\"Sale Day\", \"Tenant Id\")"));
            Assert.That(plan.Script, Does.Contain("\"archive\".\"early\"\"; bucket\""));
            Assert.That(plan.Script, Does.Contain("FROM (DATE '2026-01-01', MINVALUE) TO (DATE '2026-01-02', MINVALUE)"));
            Assert.That(plan.Commands!.Select(command => command.Operation), Is.EqualTo(new[]
                { "DropTable", "CreateTable", "CreateTable", "CreateTable" }));
            Assert.That(planner.PlanSchema(contract, Options(Policy() with { DropIfExists = true })).Commands, Is.EqualTo(plan.Commands));
        }
    }

    [TestCase("order", "schema/sales/properties/day/partitionKeyPosition")]
    [TestCase("duplicate", "schema/sales/properties/tenant/partitionKeyPosition")]
    [TestCase("inactive", "schema/sales/properties/tenant/partitionKeyPosition")]
    [TestCase("physical-name", "$.partitionPolicy.keys")]
    [TestCase("non-table", "$.partitionPolicy.asset")]
    [TestCase("replacement-scope", "$.partitionPolicy.dropIfExists")]
    [TestCase("missing-bounds", "$.partitionPolicy.partitions")]
    [TestCase("bad-date", "$.partitionPolicy.partitions[0].lower[0]")]
    [TestCase("unique", "$.partitionPolicy")]
    [TestCase("foreign-key", "$.partitionPolicy")]
    [TestCase("strategy", "$.partitionPolicy.strategy")]
    [TestCase("version", "$.partitionPolicy.engine")]
    [TestCase("dialect", "$.partitionPolicy.engine")]
    public void InvalidRequestsHaveLocatedErrorsAndNoCommands(string scenario, string path)
    {
        var policy = Policy();
        var contract = Contract();
        var asset = contract.Assets[0];
        switch (scenario)
        {
            case "order": policy = policy with { Keys = ["tenant", "day"] }; break;
            case "duplicate": contract = Contract(tenant: Tenant with { PartitionKey = Tenant.PartitionKey! with { Position = 1 } }); break;
            case "inactive": contract = Contract(tenant: Tenant with { PartitionKey = Tenant.PartitionKey! with { Position = -1 } }); break;
            case "physical-name": policy = policy with { Keys = ["Sale Day", "Tenant Id"] }; break;
            case "non-table": contract = contract with { Assets = [asset with { Kind = AssetKind.View }] }; break;
            case "replacement-scope":
                policy = policy with { DropIfExists = true };
                contract = contract with { Assets = [asset, asset with { Id = "second", Name = "second" }] };
                break;
            case "missing-bounds": policy = policy with { Partitions = [] }; break;
            case "bad-date": policy = policy with { Partitions = [policy.Partitions[0] with { Lower = [new("date", "2026-02-31"), new("minimum")] }] }; break;
            case "unique": contract = Contract(day: Day with { Constraints = [new("unique", true)] }); break;
            case "foreign-key":
                var reference = new DataAsset("refs", "refs", null, null, AssetKind.Table,
                    new([new("id", "integer")], Relationships: [new(["id"], "sales", ["tenant"])]));
                contract = contract with { Assets = [asset, reference] };
                break;
            case "strategy": policy = policy with { Strategy = "hash" }; break;
            case "version": policy = policy with { ServerMajorVersion = 18 }; break;
        }
        // Physical names alone must never resolve to the canonical key, even without source declarations.
        if (scenario == "physical-name")
            contract = Contract(day: Day with { PartitionKey = null }, tenant: Tenant with { PartitionKey = null });
        var plan = Planner(scenario == "dialect" ? "cockroachdb" : "postgresql").PlanSchema(contract, Options(policy));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Commands, Is.Null);
            Assert.That(plan.Script, Is.Empty);
            Assert.That(plan.Diagnostics.Any(diagnostic => diagnostic.Code == "PROV009" && diagnostic.SourcePath == path), Is.True,
                string.Join(Environment.NewLine, plan.Diagnostics));
        }
    }

    [Test]
    public void ProvisioningPlansOfflineAndInvalidRequestsNeverOpen()
    {
        var connection = new Mock<ConnectionUrl>("pgsql://unused/db");
        connection.Setup(url => url.Dialect).Returns(OfflineSqlDialects.Resolve("postgresql"));
        var provisioner = new DubUrlProvisioner(connection.Object);
        var policy = Policy();
        var contract = Contract();
        var offline = Planner().PlanSchema(contract, Options(policy));
        var provisioning = provisioner.PlanSchema(contract, Options(policy));
        Assert.That(provisioning.Commands, Is.EqualTo(offline.Commands));

        var invalid = provisioner.DeploySchema(contract, Options(policy with { Partitions = [] }));
        Assert.That(invalid.Any(item => item.Code == "PROV009"), Is.True);
        connection.Verify(url => url.Open(), Times.Never);
    }

#if NET10_0_OR_GREATER
    [Test]
    public void PostgreSql17RoutesBoundaryAndNullRowsAndReplacesTheLayout()
    {
        var connectionString = Environment.GetEnvironmentVariable("PACKATA_POSTGRES_PARTITION_TEST_CONNECTION");
        if (string.IsNullOrEmpty(connectionString))
            Assert.Ignore("Set PACKATA_POSTGRES_PARTITION_TEST_CONNECTION to a disposable PostgreSQL 17 database.");
        using var db = new NpgsqlConnection(connectionString);
        db.Open();
        Assert.That(db.PostgreSqlVersion.Major, Is.EqualTo(17));
        DbProviderFactories.RegisterFactory("Npgsql", NpgsqlFactory.Instance);
        var registry = new ProviderCatalogBuilder().AddModule(new AttributeProviderModule(typeof(PgsqlDialect).Assembly)).Build();
        var uri = new ConnectionStringConverter().Convert("pgsql", connectionString!);
        var url = new ConnectionUrl(uri.ToString(redactPassword: false), registry);
        var provisioner = new DubUrlProvisioner(url);
        var tag = "partition_" + Guid.NewGuid().ToString("N")[..10];
        var parent = "\"" + tag + "\".\"sales\"";
        var policy = Policy() with
        {
            Schema = tag,
            Partitions =
            [
                Policy().Partitions[0] with { Name = "early_bucket", Schema = tag },
                new("default_bucket", tag, "default")
            ]
        };
        var contract = Contract(day: Day with { Nullable = true }, withPrimaryKey: false);
        Execute(db, $"CREATE SCHEMA \"{tag}\"");
        try
        {
            Assert.That(provisioner.DeploySchema(contract, Options(policy)), Is.Empty);
            Execute(db, $"INSERT INTO {parent} VALUES (DATE '2026-01-01', 1), (DATE '2026-01-02', 1), (NULL, 2)");
            using (var command = db.CreateCommand())
            {
                command.CommandText = $"SELECT c.relname FROM {parent} AS r JOIN pg_catalog.pg_class c ON c.oid = r.tableoid ORDER BY r.\"Sale Day\" NULLS LAST";
                using var reader = command.ExecuteReader();
                var names = new List<string>();
                while (reader.Read()) names.Add(reader.GetString(0));
                Assert.That(names, Is.EqualTo(new[] { "early_bucket", "default_bucket", "default_bucket" }));
            }

            var replacement = policy with
            {
                DropIfExists = true,
                Partitions = [policy.Partitions[0] with { Name = "new_bucket" }, policy.Partitions[1]]
            };
            Assert.That(provisioner.DeploySchema(contract, Options(replacement)), Is.Empty);
            using var count = db.CreateCommand();
            count.CommandText = $"SELECT count(*) FROM {parent}";
            Assert.That(count.ExecuteScalar(), Is.EqualTo(0L));
            using var old = db.CreateCommand();
            old.CommandText = $"SELECT to_regclass('{tag}.early_bucket') IS NULL";
            Assert.That(old.ExecuteScalar(), Is.EqualTo(true));
        }
        finally
        {
            Execute(db, $"DROP SCHEMA \"{tag}\" CASCADE");
        }
    }

    private static void Execute(NpgsqlConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
#endif

    private static RelationalSchemaPlanner Planner(string dialect = "postgresql") => new(OfflineSqlDialects.Resolve(dialect));
    private static ContractProvisioningOptions Options(RelationalPartitionPolicy policy) => new() { PartitionPolicy = policy };
    private static DataContract Contract(DataField? day = null, DataField? tenant = null, bool withPrimaryKey = true)
        => new(new("sales"), new(), [new("sales", "sales", null, null, AssetKind.Table,
            new([day ?? Day, tenant ?? Tenant], withPrimaryKey ? ["day", "tenant"] : []))], [], new());

    private static RelationalPartitionPolicy Policy() => new(1, "sales", "postgresql", 17, "range", ["day", "tenant"],
        [
            new("early\"; bucket", "archive", "range", [new("date", "2026-01-01"), new("minimum")],
                [new("date", "2026-01-02"), new("minimum")]),
            new("other", "archive", "default")
        ]) { Schema = "reporting" };
}
