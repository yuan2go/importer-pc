using Ipc.Application.Contracts;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Platform;

internal static class CameraChainReliability
{
    static void Check(bool ok, string detail) { if (!ok) throw new InvalidOperationException(detail); Console.WriteLine("PASS CHAIN20 " + detail); }
    public static async Task Run(string workspace, string root)
    {
        Console.WriteLine("Synthetic native API/loopback peer, actual MVID acquisition path/Application/SQLite. Physical camera/customer RCS NOT_RUN.");
        await CameraSingleFrameRecovery.Run(workspace, Path.Combine(root, "incomplete"));
        await using (var h = new CameraRoundHarness(workspace, Path.Combine(root, "content"), 30000))
        {
            await h.StartAsync(); var source = h.Factory.Sources[h.Left];
            var invalidFrame = CameraRoundHarness.Barcode("SYNTH-REJECTED");
            h.Api(h.Left).EnqueueNative(invalidFrame, 1, [], new MvsFrameRejection("InvalidEncoding", "Synthetic native encoding failure"));
            await CameraRoundHarness.Until(() => Task.FromResult(source.ReadDiagnostics().RejectedFrames == 1));
            Check(source.Failure.Length == 0 && h.Peer.Requests.IsEmpty && source.ReadDiagnostics().OriginalFrameCopies == 0,
                "driver rejects invalid encoding without POST, raw copy or camera fence");
            h.Api(h.Left).Enqueue(new(new byte[256 * 256], 256, 256), 2);
            await CameraRoundHarness.Until(() => Task.FromResult(source.ReadDiagnostics().EmptyFrames > 0));
            Check(source.ReadDiagnostics().OriginalFrameCopies == 0, "blank frame makes no archival full-frame copy");
            h.Api(h.Left).Enqueue(CameraRoundHarness.Barcode("SYNTH-AFTER-BAD-QR"), 3);
            await CameraRoundHarness.Until(async () => (await h.App.SnapshotAsync()).Operations.Any(o => o.State == ParcelState.SlotResolved));
            Check(h.Peer.Requests.Count == 1 && source.Failure.Length == 0 && source.ReadDiagnostics().OriginalFrameCopies == 1,
                "next valid frame resolves on same camera and copies its original exactly once");
        }
        // Managed HTTP ownership and queue/stop boundaries are exercised by
        // SmDispatchResources, SmRoundLifecycle and SmArrivalCameraChecks.
        using (var pool = new MvsOriginalFrames())
        {
            pool.Enable(); var held = Enumerable.Range(0, 32).Select(_ => pool.Reserve(4096, 64, 64, default)!).ToArray();
            using var stop = new CancellationTokenSource(100);
            try { pool.Reserve(4096, 64, 64, stop.Token); throw new Exception("Pool quota ignored"); }
            catch (OperationCanceledException) { Check(pool.Count == 32, "full original pool wait cancels without allocating an extra frame or leaking ownership"); }
            foreach (var frame in held) frame.Dispose(); Check(pool.Count == 0, "all reserved frame owners release cleanly after cancellation");
        }
        await SportmasterRcs.ConnectionEvidenceChecks(workspace, Path.Combine(root, "connection"));
    }
}
