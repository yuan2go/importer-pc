using System.Diagnostics;
using Ipc.Application.Contracts;
using Ipc.Operations;
using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class OperationsPublicationTests : CoreRegression
{
    [TestMethod]
    public async Task PublishedSnapshotIsProjectedOnceForConcurrentReaders()
    {
        var projections = 0;
        var cache = new OperationsPublicationCache((snapshot, at) =>
        {
            Interlocked.Increment(ref projections);
            return OperationsProtocol.Project(snapshot, at);
        });
        var config = Wire.Decode<ParcelConfiguration>(File.ReadAllText(Path.Combine(RepositoryRoot(),
            "tests", "Ipc.Application.Verification", "sportmaster.synthetic.json")));
        var source = new ParcelSnapshot(Guid.NewGuid(), config.ApplicationId, 7, "Ready", false, [], [], [],
            new(1, config, null, "Effective", null), Positions: []);
        var stale = Stopwatch.GetTimestamp() - (long)((OperationsProtocol.Freshness.TotalSeconds + 10) * Stopwatch.Frequency);
        // A deliberately unparseable payload proves the no-reader and stale
        // paths do not deserialize a publication.
        cache.Publish(new(source.RuntimeId, stale, "invalid JSON", null, null));
        Assert.IsNull(cache.Read());

        var publication = new ParcelSnapshotPublication(source.RuntimeId, Stopwatch.GetTimestamp(), Wire.Encode(source), null, null);
        cache.Publish(publication);
        cache.Publish(publication);
        Assert.AreEqual(0, projections, "Two publications with no reader should cost no projection.");

        var overviews = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(cache.Read)));
        Assert.IsNotNull(overviews[0]);
        Assert.IsTrue(overviews.All(item => ReferenceEquals(item, overviews[0])));
        // A health-only or repeated publication cannot refresh the origin timestamp.
        cache.Publish(publication);
        Assert.AreSame(overviews[0], cache.Read());
        Assert.AreEqual(1, projections, "One publication should be projected once across all readers.");

        cache.Clear();
        Assert.IsNull(cache.Read());
        Assert.AreEqual(1, projections);
    }
}
