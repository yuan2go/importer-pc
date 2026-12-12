using System.Diagnostics;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Platform;

internal static class ReaderRobustnessChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); Console.WriteLine("PASS READER " + message); }
    internal static async Task Run(string workspace, string root)
    {
        await using var h = new CameraRoundHarness(workspace, Path.Combine(root, "reader28"), barcodeFilter: new("", "BG-28")) { StationClock = new ManualTimeProvider() };
        await h.StartAsync();
        await SnapshotOrdering(h);
    }
    internal static async Task HikrobotCameraAddress(string workspace, string root)
    {
        await using var fixture = new ManualSupplyHarness(workspace, root, deferred: false);
        await fixture.StartAsync(ready: false);
        var model = new SupplyStationViewModel(fixture.App);
        await model.RefreshAsync();
        foreach (var (lane, ip) in new[] { (model.Left, "192.0.2.21"), (model.Right, "192.0.2.22") })
        {
            Check(lane.CameraAddress == UiText.Get("Work.CameraAddress") + ip && lane.ReaderIdentity == ip + " · " + lane.ReaderId,
                "the built-in Hikrobot IP and configured reader identity are visible on " + lane.PositionId);
        }
    }

    internal static async Task GlobalOperationLanguage(string workspace, string root)
    {
        await using var fixture = new ManualSupplyHarness(workspace, root, deferred: false);
        await fixture.StartAsync();
        await ManagementModeFixture.Authorize(fixture.App);
        foreach (var camera in fixture.Factory.Cameras.Values) camera.ConfirmConnected();
        var model = new SupplyStationViewModel(fixture.App);
        var notices = 0;
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.GlobalOperationFeedback)) notices++; };
        try
        {
            await model.RefreshAsync();
            foreach (var operation in new[] { "Work.Global.Pause", "Work.Resume" })
            {
                UiText.SetLanguage("zh-CN");
                if (operation == "Work.Global.Pause") await model.PauseAsync();
                else await model.CommandAsync("Resume");
                foreach (var locale in new[] { "zh-CN", "en-US", "ru-RU" })
                {
                    var before = notices;
                    UiText.SetLanguage(locale);
                    model.RefreshLanguage();
                    var rendered = model.GlobalOperationFeedback;
                    Check(notices > before && model.GlobalReceiptCommitted && rendered ==
                        UiText.Get(operation) + " · " + UiText.Get("Work.Global.Committed") &&
                        (locale == "zh-CN" || !System.Text.RegularExpressions.Regex.IsMatch(rendered, @"[\u3400-\u9fff]")),
                        "global action receipt redraws in " + locale + " for " + operation);
                }
            }
            Check(!(await fixture.App.SnapshotAsync()).Paused, "the localized resume receipt follows the durable workstation state");
        }
        finally { UiText.SetLanguage("zh-CN"); }
    }

    static async Task SnapshotOrdering(CameraRoundHarness h)
    {
        var vm = new SupplyStationViewModel(h.App); await vm.RefreshAsync(); vm.SetViewport(1366, 768);
        await h.TrayAsync(h.Left, TrayPresence.Present); await h.TrayAsync(h.Right, TrayPresence.Present);
        h.Api(h.Left).Enqueue(CameraRoundHarness.Barcode("SYNTH-RETIRED-28"), 1);
        h.Api(h.Right).Enqueue(CameraRoundHarness.Barcode("SYNTH-RIGHT-28"), 1);
        await CameraRoundHarness.Until(async () => { await vm.RefreshAsync(); return vm.Left.ShowConfirmedTask && vm.Right.ShowConfirmedTask; });
        var old = vm.Snapshot!;
        h.Api(h.Left).Enqueue(new(Enumerable.Repeat((byte)180, 640 * 240).ToArray(), 640, 240), 2);
        await CameraRoundHarness.Until(async () => { await vm.RefreshAsync(); return vm.Snapshot!.CameraReads.Any(f => f.PositionId == "left" && f.Frame.FrameNumber == 2); });
        Check(vm.Left.ShowConfirmedTask && h.Peer.Requests.Count == 2, "no-code frame cannot retire current-round display authority");
        // This headless projection has no WPF rendering loop. Deliver the first
        // visible frame before removing the parcel, as StationLaneControl does.
        Check(vm.Left.NeedsFirstFrame, "a snapshot alone cannot start the previous-result display interval");
        vm.Left.MarkSuccessShown();
        await h.TrayAsync(h.Left, TrayPresence.Absent); await SmRoundFixture.NextVehicleAsync(h.App, "left"); await vm.RefreshAsync();
        h.Api(h.Left).Enqueue(CameraRoundHarness.Barcode("BG-28"), 3);
        await CameraRoundHarness.Until(async () => { await vm.RefreshAsync(); return vm.Snapshot!.CameraReads.Any(f => f.PositionId == "left" && f.Frame.FrameNumber == 3); });
        Check(vm.Left.ShowRecentChute && vm.Left.CurrentRound is null && h.Peer.Requests.Count == 2,
            "an excluded bottom code on the new empty car does not erase the previous-result summary or create a parcel");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.App.Boundary = point =>
        {
            if (point != "BeforeIngressDurable") return;
            entered.TrySetResult();
            try { if (!release.Task.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Snapshot/stream regression gate timed out"); }
            finally { exited.TrySetResult(); }
        };
        try
        {
            h.Api(h.Left).Enqueue(CameraRoundHarness.Barcode("SYNTH-NEW-28"), 4);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // No stream subscription: exactly the snapshot-first/new-window path.
            await vm.RefreshAsync();
            Check(!vm.Left.ShowConfirmedTask && !vm.Left.ShowRecentChute && !vm.Left.CanViewCurrentPicture && vm.Left.DisplaySlot != "SYNTH-CHUTE" && vm.Left.Barcode != "SYNTH-RETIRED-28" && vm.Right.ShowConfirmedTask,
                "snapshot before its UI stream cue cannot restore retired barcode, slot or picture; right position remains current");
            var snapshot = vm.Snapshot!; var frame = snapshot.CameraReads.Single(f => f.PositionId == "left"); var cue = snapshot.ReadFeedbacks.Single(r => r.PositionId == "left");
            Check(frame.Frame.FrameNumber == 4 && cue.HasFormalCandidates && cue.DetectedTicks == frame.Frame.CompletedTicks && vm.Left.Input is null && vm.Left.CurrentRound is null,
                "one snapshot carries matching frame/read watermarks even while the new durable input is not yet written");
            var reopened = new SupplyStationViewModel(h.App); reopened.SetViewport(1366, 768);
            await reopened.AcceptPublishedSnapshotAsync(snapshot, default);
            Check(!reopened.Left.ShowConfirmedTask && reopened.Left.Barcode == "", "a new window waits for the admitted current round instead of presenting an uncommitted fast cue");
            var missingCue = new SupplyStationViewModel(h.App); missingCue.SetViewport(1366, 768);
            await missingCue.AcceptPublishedSnapshotAsync(snapshot with { ReadFeedbacks = [] }, default);
            Check(!missingCue.Left.ShowConfirmedTask && missingCue.Left.Barcode == "" && !missingCue.Left.CanViewCurrentPicture,
                "a snapshot lacking the companion cue fails closed using the exact latest frame identity");
            await vm.AcceptPublishedSnapshotAsync(old, default);
            Check(!vm.Left.ShowConfirmedTask, "late prior snapshot cannot revive an already superseded camera result");
        }
        finally
        {
            release.TrySetResult(); h.App.Boundary = null;
            if (entered.Task.IsCompleted) await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await CameraRoundHarness.Until(async () => { await vm.RefreshAsync(); return vm.Left.ShowConfirmedTask && vm.Left.Barcode == "SYNTH-NEW-28"; });
        Check(h.Peer.Requests.Count == 3 && vm.Left.Input!.Observation.SourceEventId == "mvid.frame.4", "only the matched new observation and its original RCS response restore a confirmed task");
    }
}
