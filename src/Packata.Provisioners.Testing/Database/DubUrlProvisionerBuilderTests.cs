using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Microsoft.Data.SqlClient;
using Npgsql;
using Packata.Provisioners.Database;

namespace Packata.Provisioners.Testing.Database;

public class DubUrlProvisionerBuilderTests
{
    [Test]
    public void Build_Local_Success()
    {
        var builder = new DubUrlProvisionerBuilder();
        var provisioner = builder.Using("mssql").Local().WithDatabase("mydb").Build();
        Assert.That(provisioner, Is.Not.Null);
        Assert.That(provisioner, Is.TypeOf<DubUrlProvisioner>());
        Assert.That(((DubUrlProvisioner)provisioner).ConnectionUrl.Url, Is.EqualTo("mssql://./mydb"));
    }

    [Test]
    public void Build_Remote_Success()
    {
        var builder = new DubUrlProvisionerBuilder();
        var provisioner = builder.Using("mssql").OnServer("123.123.123.123").WithDatabase("mydb").Build();
        Assert.That(provisioner, Is.Not.Null);
        Assert.That(provisioner, Is.TypeOf<DubUrlProvisioner>());
        Assert.That(((DubUrlProvisioner)provisioner).ConnectionUrl.Url, Is.EqualTo("mssql://123.123.123.123/mydb"));
    }

    [Test]
    public void Build_Memory_Success()
    {
        var builder = new DubUrlProvisionerBuilder();
        var provisioner = builder.Using("duck").InMemory().WithDatabase("mydb").Build();
        Assert.That(provisioner, Is.Not.Null);
        Assert.That(provisioner, Is.TypeOf<DubUrlProvisioner>());
        Assert.That(((DubUrlProvisioner)provisioner).ConnectionUrl.Url, Is.EqualTo("duck://memory/mydb"));
    }

    [Test]
    public void Build_Credentials_Success()
    {
        var builder = new DubUrlProvisionerBuilder();
        var provisioner = builder.Using("mssql")
            .OnServer("123.123.123.123")
            .WithDatabase("mydb")
            .WithCredentials("admin", "pass123")
            .Build();
        Assert.That(provisioner, Is.Not.Null);
        Assert.That(provisioner, Is.TypeOf<DubUrlProvisioner>());
        var url = ((DubUrlProvisioner)provisioner).ConnectionUrl;
        Assert.That(url.Url, Is.EqualTo("mssql://123.123.123.123/mydb"));
        using var connection = url.Connect();
        var credentials = new SqlConnectionStringBuilder(connection.ConnectionString);
        Assert.That(credentials.UserID, Is.EqualTo("admin"));
        Assert.That(credentials.Password, Is.EqualTo("pass123"));
    }

    [Test]
    public void Build_PostgreSql_Credentials_Success()
    {
        var provisioner = (DubUrlProvisioner)new DubUrlProvisionerBuilder().Using("postgres")
            .OnServer("server").WithDatabase("mydb").WithCredentials("alice", "sentinel/#%:&+").Build();
        Assert.That(provisioner.ConnectionUrl.Url, Is.EqualTo("postgres://server/mydb"));
        using var connection = provisioner.ConnectionUrl.Connect();
        var credentials = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        Assert.Multiple(() =>
        {
            Assert.That(credentials.Username, Is.EqualTo("alice"));
            Assert.That(credentials.Password, Is.EqualTo("sentinel/#%:&+"));
        });
    }
}
