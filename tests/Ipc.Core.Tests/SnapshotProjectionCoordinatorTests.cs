using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class SnapshotProjectionCoordinatorTests : CoreRegression
{
    static ParcelSnapshot CreateSnapshot()
    {
        var config = Wire.Decode<ParcelConfiguration>(File.ReadAllText(Path.Combine(RepositoryRoot(),
            "tests", "Ipc.Application.Verification", "sportmaster.synthetic.json")));
        var now = DateTimeOffset.UnixEpoch;
        var request = new FrozenRequest("request", config.ApplicationId, "original", "admission", "Wcs",
            config.Wcs!, "implementation", "configuration", "fixture payload", "hash", now);
        var operation = new ParcelOperation("original", "admission", "SYNTH", "observation", now, "configuration",
            config, [], config.Weight, null, ParcelState.WcsUnknown, null, new(request, StageState.Unknown, 1, []), null, null);
        return new(Guid.NewGuid(), config.ApplicationId, 7, "Ready", false, [], [operation], [],
            new(1, config, null, "Effective", null));
    }

    static ParcelOperation Redact(ParcelOperation operation) =>
        operation with { Wcs = operation.Wcs! with { Request = operation.Wcs.Request with { Payload = "" } } };

    [TestMethod]
    public void SameRevisionReusesOperationEncodingAcrossHeaderChanges()
    {
        var cache = new SnapshotProjectionCoordinator();
        var source = CreateSnapshot();
        var encodings = 0;
        void Count(string point) { if (point == "SnapshotEncoding") encodings++; }

        var array = cache.EncodeOperations(source, true, Redact, Count);
        var first = cache.EncodeHeader(source, array);
        var changed = source with { AuxiliaryReasons = ["diagnostic changed"] };
        var nextArray = cache.EncodeOperations(changed, true, Redact, Count);
        var next = cache.EncodeHeader(changed, nextArray);

        Assert.AreSame(array, nextArray);
        Assert.AreEqual(1, encodings);
        Assert.AreNotEqual(first, next);
        Assert.AreSame(next, cache.EncodeHeader(changed, nextArray));
        using var json = JsonDocument.Parse(next);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(changed, Wire.Json), json.RootElement));

        cache.EncodeOperations(changed with { Revision = source.Revision + 1 }, true, Redact, Count);
        Assert.AreEqual(2, encodings);
    }

    [TestMethod]
    public void BothAuthorizationTransitionsInvalidateTheArrayAndComposedSnapshot()
    {
        var cache = new SnapshotProjectionCoordinator();
        var source = CreateSnapshot();
        var encodings = 0;
        void Count(string point) { if (point == "SnapshotEncoding") encodings++; }

        string Read(bool authorized)
        {
            var array = cache.EncodeOperations(source, authorized, Redact, Count);
            return Wire.Decode<ParcelSnapshot>(cache.EncodeHeader(source, array)).Operations.Single().Wcs!.Request.Payload;
        }

        Assert.AreEqual("", Read(false));
        Assert.AreEqual("fixture payload", Read(true));
        Assert.AreEqual("fixture payload", Read(true));
        Assert.AreEqual("", Read(false));
        Assert.AreEqual(3, encodings);
    }
}
