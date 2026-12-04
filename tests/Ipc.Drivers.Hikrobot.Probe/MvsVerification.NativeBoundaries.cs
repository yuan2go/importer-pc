using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Platform;

internal static partial class MvsVerification
{
    static RecognitionSymbol[] Code(string text) => [new(text, "Code128", [], 0)];

    static async Task NativeBoundaries()
    {
        foreach (var mode in new[] { "read-result", "observe-only" })
        {
            using var pixels = new PixelLoan(4);
            var api = new Fake();
            await using var source = Source(api, new(), new() { ["device.ip"] = api.Ip, ["entity.mode"] = mode, ["motion.still-ms"] = "0" });
            var observations = new ConcurrentQueue<Observation>();
            await source.StartControlledAsync(mode, o => { observations.Enqueue(o); return true; }, _ => { }, default);
            api.Frames.Enqueue(pixels.Frame with { NativeSymbols = Code("SYNTH-CODE") });
            await Until(() => source.ReadDiagnostics().Delivered == 1);
            Check(observations.Single().Kind == (mode == "read-result" ? "Read" : "UncorrelatedRead") &&
                !api.HasFrame && api.Freed == 1, "native observation mode is explicit and dispatch follows SDK loan release");
        }
        using var held = new PixelLoan(4);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var blocked = new Fake { Acquiring = () => { entered.Set(); release.Wait(); } };
        var lease = new Lease();
        await using var owned = Source(blocked, lease, new() { ["device.ip"] = blocked.Ip, ["motion.still-ms"] = "0" });
        var received = new ConcurrentQueue<Observation>();
        await owned.StartControlledAsync("stop-while-decoding", o => { received.Enqueue(o); return true; }, _ => { }, default);
        blocked.Frames.Enqueue(held.Frame with { NativeSymbols = Code("SYNTH-STOP") });
        try
        {
            await Until(() => entered.IsSet);
            using var stop = new CancellationTokenSource(30);
            try { await owned.StopAsync(stop.Token); throw new InvalidOperationException("Native stop returned while blocked"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(lease.Releases == 0, "cancelled stop preserves the active native SDK owner");
        }
        finally { release.Set(); }
        await owned.StopAsync(default);
        Check(received.IsEmpty && owned.Undelivered is { SourceEventId: "mvid.frame.1" } original &&
            original.Codes.SequenceEqual(["SYNTH-STOP"]) && blocked.Freed == 1 && lease.Releases == 1,
            "stop during native recognition retains its original result without submitting or leaking its SDK loan");
        await Reject(() => owned.StartControlledAsync("unsafe-restart", _ => true, _ => { }, default));
    }

    sealed class PixelLoan : IDisposable
    {
        readonly byte[] bytes;
        GCHandle pinned;
        internal PixelLoan(int size) { bytes = Enumerable.Range(0, size).Select(i => (byte)(i * 20)).ToArray(); pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned); }
        internal MvsFrame Frame => new(pinned.AddrOfPinnedObject(), 2, 2, MvidNative.Mono8, (ulong)bytes.Length, 1, 0, 0) { NativeSymbols = [] };
        public void Dispose() { if (pinned.IsAllocated) pinned.Free(); }
    }
}
