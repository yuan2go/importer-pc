using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using Ipc.Application.Contracts;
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
        var owners = new[]
        {
            typeof(SnapshotProjectionCoordinator), typeof(SmInductionState), typeof(CameraInspectionState),
            typeof(PresentationSubscriptionState), typeof(PositionControlState)
        };
        foreach (var type in owners)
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
            "arrivalConfirmations", "arrivalVisualBaselines", "membershipConfirmations", "arrivalBoundaryWorkers",
            "inspectionControl", "inspectionExportControl", "collectingInspection", "lastInspectionSession",
            "inspectionStoreFailure", "inspectionStore", "nextInspectionRetention", "inspectionRetention",
            "inspectionExpiryQueued", "singleReadInspection", "presentationGate", "presentationSubscribers",
            "presentationReaderStates", "presentationChanges", "presentationSnapshotJson", "presentationSnapshotInputs",
            "presentationFailure", "presentationVersion", "presentationSnapshotTicks", "presentationPublisher",
            "positionControls", "supplySuspendedReaders"
        };
        Assert.IsEmpty(fields.Select(field => field.Name).Intersect(moved));
    }

    [TestMethod]
    public void ReplacingArrivalPortClearsOnlyItsConfirmationCaches()
    {
        var state = new SmInductionState();
        state.MembershipConfirmations["left"] = (1, true);
        state.ArrivalConfirmations["left"] = ("vehicle", default);
        state.ArrivalCaptures["camera"] = new("arrival", "placement", "epoch", "boundary", 1, true, default);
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
    [TestMethod]
    public void CameraAdmissionUsesOnePublishedCaptureBoundary()
    {
        using var session = new CancellationTokenSource();
        var clock = TimeProvider.System;
        var now = clock.GetUtcNow();
        var capture = new SmInductionState.ArrivalCapture("A", "P2", "reader", "cutover-2", 100, true,
            new(now, now.AddMinutes(1), clock.GetTimestamp(), session.Token));
        var frame = new Ipc.Platform.Observation("id", "left", "reader", "event", 1, "admission", "Read", ["code"], null, now)
        { ArrivalGeneration = "A", CaptureBoundaryId = "cutover-2", CaptureTicks = 100 };
        Assert.IsTrue(capture.Accepts(frame, clock));
        Assert.IsFalse((capture with { Ready = false }).Accepts(frame, clock));
        Assert.IsFalse(capture.Accepts(frame with { Epoch = "retired" }, clock));
        Assert.IsFalse(capture.Accepts(frame with { ArrivalGeneration = "B" }, clock));
        Assert.IsFalse(capture.Accepts(frame with { CaptureBoundaryId = "cutover-1" }, clock));
        Assert.IsFalse(capture.Accepts(frame with { CaptureTicks = 99 }, clock));
        session.Cancel();
        Assert.IsFalse(capture.Accepts(frame, clock));
    }

    [TestMethod]
    public async Task ClosingPresentationSubscriptionsReleasesPendingReadsAndSubscriberBudget()
    {
        var state = new PresentationSubscriptionState();
        IParcelPresentationSubscription subscriber;
        lock (state.Sync) subscriber = state.AddSubscriber(Guid.NewGuid());
        using (subscriber)
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var pending = subscriber.ReadSnapshotAsync(budget.Token).AsTask();
            Assert.IsFalse(pending.IsCompleted);

            state.CloseSubscribers();
            state.CloseSubscribers();

            await Assert.ThrowsExactlyAsync<ChannelClosedException>(() => pending);
            Assert.AreEqual(0, state.SubscriberCount);
        }
    }

    [TestMethod]
    public void InspectionExpiryHasOneOwnerUntilCleanupCompletes()
    {
        var state = new CameraInspectionState();
        Assert.IsTrue(state.TryQueueExpiry());
        Assert.IsFalse(state.TryQueueExpiry());
        Assert.AreEqual(1, state.Control.CurrentCount);
        Assert.AreEqual(1, state.ExportControl.CurrentCount);
        state.CompleteExpiry();
        Assert.IsTrue(state.TryQueueExpiry());
    }

    [TestMethod]
    public void PositionControlDefaultsToEnabledWithoutChangingOtherPositions()
    {
        var state = new PositionControlState();
        var disabled = state.Get("left") with { Mode = StationPositionMode.Disabled, Revision = 1 };
        state.Controls["left"] = disabled;
        state.SuspendedReaders.Add("left-camera");

        Assert.AreEqual(disabled, state.Get("left"));
        Assert.AreEqual(StationPositionMode.Enabled, state.Get("right").Mode);
        Assert.AreEqual(0L, state.Get("right").Revision);
        Assert.HasCount(1, state.Controls);
        Assert.IsFalse(state.SuspendedReaders.Contains("right-camera"));
    }
}
