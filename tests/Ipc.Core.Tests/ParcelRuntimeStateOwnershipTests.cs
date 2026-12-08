using System.Collections.Concurrent;
using System.Reflection;
using Ipc.Application.ParcelFlow;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class ParcelRuntimeStateOwnershipTests
{
    [TestMethod]
    public void RuntimeOwnsOneReadonlyInstanceOfEachStateContainer()
    {
        var fields = typeof(ParcelRuntime).GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
        foreach (var type in new[] { typeof(SnapshotProjectionCoordinator), typeof(SmInductionState) })
        {
            var field = fields.Single(f => f.FieldType == type);
            Assert.IsTrue(field.IsInitOnly, field.Name);
        }

        var moved = new[]
        {
            "archiveCount", "archiveCountOwnership", "archiveCountRead", "archiveCountReadRevision",
            "operationProjectionRevision", "operationProjectionAuthorized", "operationProjectionJson",
            "snapshotHeaderJson", "snapshotEncodedJson", "smRounds", "smCurrentRounds", "smCycles",
            "smRoundPictures", "smExecutions", "smSendWaits", "smSuppressed", "smPresenceTimes",
            "smPresenceCaptureTicks", "smContinuousPresence", "smReadIntervals", "arrivalCaptures",
            "arrivalConfirmations", "arrivalVisualBaselines", "membershipConfirmations", "arrivalBoundaryWorkers"
        };
        Assert.IsEmpty(fields.Select(field => field.Name).Intersect(moved));
    }

    [TestMethod]
    public void ReplacingArrivalPortClearsOnlyItsConfirmationCaches()
    {
        var state = new SmInductionState();
        state.MembershipConfirmations["left"] = (1, true);
        state.ArrivalConfirmations["left"] = new("station", "left", "vehicle", "present", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1));
        state.ArrivalCaptures["camera"] = new("arrival", "epoch", true, DateTimeOffset.UnixEpoch);
        state.ArrivalVisualBaselines["left"] = ("arrival", "epoch", "reference");
        state.ReadIntervals["camera"] = 500;
        state.CurrentRounds["left"] = "round";
        state.ArrivalBoundaryWorkers.Add("camera");

        state.ClearArrivalConfirmations();

        Assert.IsEmpty(state.MembershipConfirmations);
        Assert.IsEmpty(state.ArrivalConfirmations);
        Assert.IsInstanceOfType<ConcurrentDictionary<string, SmInductionState.ArrivalCapture>>(state.ArrivalCaptures);
        Assert.IsEmpty(state.ArrivalCaptures);
        Assert.IsInstanceOfType<ConcurrentDictionary<string, int>>(state.ReadIntervals);
        Assert.AreEqual(500, state.ReadIntervals["camera"]);
        Assert.AreEqual("reference", state.ArrivalVisualBaselines["left"].Reference);
        Assert.AreEqual("round", state.CurrentRounds["left"]);
        Assert.IsTrue(state.ArrivalBoundaryWorkers.Contains("camera"));
    }
}
