using System.Diagnostics;
using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Platform;

static class SnapshotPublicationChecks
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS SNAPSHOT PUBLICATION " + message);
    }

    public static async Task Run(string workspace, string root)
    {
        await using var h = new ManualSupplyHarness(workspace, root, deferred: false)
        {
            // A post-acceptance probe commits a new revision. Keep the heartbeat
            // schedule fixed while the real presentation watchdog publishes twice.
            RcsHeartbeatSchedule = new SportmasterRcs.RequestClock()
        };
        await h.StartAsync();
        var admitted = await h.App.SubmitParcelBarcodeAsync(await h.Command("left", "SYNTH-SNAPSHOT-CACHE"), default);
        Check(admitted.Status == "Admitted", "fixture admits one genuine operation through the Application command");
        await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Operations.Single().State == ParcelState.SlotResolved);

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        static async Task<ParcelSnapshotPublication> ReadAfter(IParcelPresentationSubscription subscription,
            long ticks, CancellationToken token)
        {
            while (true)
            {
                var update = await subscription.ReadSnapshotAsync(token);
                if (update.PublishedTicks > ticks && update.EncodedJson is not null) return update;
            }
        }

        using (var subscription = h.App.SubscribePresentation())
        {
            var first = await ReadAfter(subscription, 0, budget.Token);
            var redacted = Wire.Decode<ParcelSnapshot>(first.EncodedJson!);
            Check(first.Snapshot is null && first.PublishedTicks > 0 && redacted.Operations.Single().Wcs?.Request.Payload == "",
                "the presentation subscription exposes the original timestamp and operator-safe encoded JSON without a detached graph");
        }

        await ManagementModeFixture.Authorize(h.App);
        var encodings = 0;
        var detachedReads = 0;
        h.App.Boundary = point =>
        {
            if (point == "SnapshotEncoding") Interlocked.Increment(ref encodings);
            if (point == "SnapshotDecoding") Interlocked.Increment(ref detachedReads);
        };
        try
        {
            var original = await h.App.SnapshotAsync();
            var detached = await h.App.SnapshotAsync();
            Check(original.Revision == detached.Revision && Volatile.Read(ref encodings) == 1 &&
                detached.Operations.Single().Wcs?.Request.Payload is { Length: > 0 },
                "two authorized reads at one revision encode the operations array once and keep the original payload");
            original.Operations[0] = original.Operations[0] with { ParcelCode = "MUTATED-COPY" };
            Check(detached.Operations[0].ParcelCode == "SYNTH-SNAPSHOT-CACHE", "mutating a snapshot does not affect a second read");

            using var observer = h.App.SubscribePresentation();
            var raw = await ReadAfter(observer, detached.PublishedTicks, budget.Token);
            var next = await ReadAfter(observer, raw.PublishedTicks, budget.Token);
            using var json = JsonDocument.Parse(next.EncodedJson!);
            var projected = Wire.Decode<ParcelSnapshot>(next.EncodedJson!);
            Check(raw.EncodedJson is not null && Wire.Decode<ParcelSnapshot>(raw.EncodedJson).Revision == detached.Revision &&
                projected.Revision == detached.Revision &&
                JsonElement.DeepEquals(json.RootElement, JsonSerializer.SerializeToElement(projected, Wire.Json)) &&
                JsonElement.DeepEquals(json.RootElement.GetProperty("Operations"), JsonSerializer.SerializeToElement(detached.Operations, Wire.Json)) &&
                Volatile.Read(ref encodings) == 1 && Volatile.Read(ref detachedReads) == 2,
                "two watchdog publications add zero detached reads and reuse the array encoding with all wire fields intact");

            var view = new SupplyStationViewModel(h.App);
            var now = DateTimeOffset.UtcNow;
            var ends = now.AddSeconds(1);
            var device = new DeviceState(h.Config.Topology!.Positions[0].ReaderDeviceId, "fixture", 1, DeviceHealth.Ready,
                now, now, ends, "fixture");
            await view.AcceptPublishedSnapshotAsync(projected with
            {
                PublishedTicks = Stopwatch.GetTimestamp(),
                Devices = [device],
                Health = [],
                Positions = projected.Positions?.Select(p => p with { Vehicle = null }).ToArray()
            });
            var lane = view.Left.ReaderId == device.DeviceId ? view.Left : view.Right;
            var ready = lane.DevicePresentation;
            var initialRcs = view.RcsState;
            var cameraNotifications = 0;
            var rcsNotifications = 0;
            var freshnessNotifications = 0;
            lane.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(lane.DevicePresentation)) cameraNotifications++;
            };
            view.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(view.RcsState)) rcsNotifications++;
                if (args.PropertyName == nameof(view.Fresh)) freshnessNotifications++;
            };
            view.RefreshFreshness(now.AddMilliseconds(300));
            view.RefreshFreshness(now.AddMilliseconds(600));
            Check(cameraNotifications == 0 && freshnessNotifications == 0 && rcsNotifications == 0,
                "two unchanged timer ticks publish no camera, freshness or RCS changes");
            view.RefreshFreshness(ends);
            view.RefreshFreshness(ends.AddMilliseconds(100));
            var expired = lane.DevicePresentation;
            Check(cameraNotifications == 1 && expired != ready && freshnessNotifications == 0 &&
                view.RcsState == initialRcs && rcsNotifications == 0,
                "a device expiry changes its own lane once without publishing unchanged RCS state");
            view.RefreshFreshness(now.AddSeconds(4));
            view.RefreshFreshness(now.AddSeconds(5));
            Check(cameraNotifications == 2 && lane.DevicePresentation != expired && freshnessNotifications == 1 &&
                !view.Fresh && rcsNotifications == (view.RcsState == initialRcs ? 0 : 1),
                "snapshot expiry retracts the original presentation exactly once");
        }
        finally { h.App.Boundary = null; }
    }
}
