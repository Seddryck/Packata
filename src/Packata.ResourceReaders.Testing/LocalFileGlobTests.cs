using NUnit.Framework;

namespace Packata.ResourceReaders.Testing;

public sealed class LocalFileGlobTests
{
    [TestCase("https://example.test/orders.csv?download=1")]
    [TestCase("s3://bucket/orders-*.csv")]
    [TestCase("file:///data/orders-%2A.csv")]
    [TestCase("file:///data/orders.csv?download=1")]
    [TestCase("data/orders[1]{old}.csv")]
    public void Parse_LeavesOrdinaryAndRemotePathsForTheStreamResolver(string path)
        => Assert.That(LocalFileGlob.Parse(path, Path.GetTempPath()), Is.Null);

    [Test]
    public void Parse_SplitsAtTheFirstWildcardSegment()
    {
        var root = Path.GetTempPath();
        var glob = LocalFileGlob.Parse(@"exports\region-?\**\orders-*.csv", root);
        Assert.That(glob!.Root, Is.EqualTo(Path.Combine(root, "exports") + Path.DirectorySeparatorChar));
        Assert.That(glob.Pattern, Is.EqualTo(@"region-?\**\orders-*.csv"));
    }
}
