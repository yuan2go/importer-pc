using System.Collections.Concurrent;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Platform;

internal static partial class MvsVerification
{
    internal static async Task VerifyPipeline()
    {
        using var pixels = new PixelLoan(4);
        var api = new Fake(); var lease = new Lease(); var reads = new ConcurrentQueue<Observation>();
        await using (var source = Source(api, lease, new() { ["motion.still-ms"] = "0", ["device.ip"] = api.Ip }))
        {
            source.EnableOriginalFrames();
            await source.StartControlledAsync("pipeline-epoch", o => { reads.Enqueue(o); return true; }, _ => { }, default);
            api.Frames.Enqueue(pixels.Frame with { NativeSymbols = Code("SYNTH-CODE") });
            await Until(() => reads.Count == 1);
            System.Runtime.InteropServices.Marshal.Copy(new byte[] { 17, 37, 57, 77 }, 0, pixels.Frame.Data, 4);
            api.Frames.Enqueue(pixels.Frame with { Number = 20, NativeSymbols = Code("SYNTH-CODE") });
            await Until(() => reads.Count == 2);
            foreach (var observation in reads)
            {
                var identity = new AcquisitionIdentity(observation.DeviceId, observation.Epoch, observation.SourceEventId, observation.AdmissionId, observation.ObservedAt)
                {
                    ArrivalGeneration = observation.ArrivalGeneration, CaptureBoundaryId = observation.CaptureBoundaryId,
                    CaptureTicks = observation.CaptureTicks, FrameNumber = observation.FrameNumber
                };
                using var original = source.RetainOriginalFrame(identity);
                Check(original.Pixels.Span.SequenceEqual(observation.FrameNumber == 1 ? new byte[] { 0, 20, 40, 60 } : new byte[] { 17, 37, 57, 77 }),
                    "same-code results keep their own original pixels even when SDK memory is reused");
                source.ReleaseOriginalFrame(identity);
            }
            Check(reads.Select(o => o.SourceEventId).SequenceEqual(["mvid.frame.1", "mvid.frame.20"]) &&
                reads.Select(o => o.Id).Distinct().Count() == 2 && api.LastStrategy == 1,
                "decoded frames keep independent observation identities under latest-frame capture");
            await source.StopAsync(default);
            Check(lease.Releases == 1 && api.Freed == 2 && !api.HasFrame, "capture and native results drain before physical release");
        }
        var healthApi = new Fake(); var enumerations = 0;
        healthApi.Enumerating = () => { Interlocked.Increment(ref enumerations); Thread.Sleep(80); };
        await using (var source = new MvsAcquisition(new("health", "health", new Dictionary<string, string> { ["motion.still-ms"] = "0", ["device.ip"] = healthApi.Ip }), healthApi, _ => new Lease()))
        {
            await source.StartControlledAsync("health-epoch", _ => true, _ => { }, default);
            uint number = 0; var deadline = DateTimeOffset.UtcNow.AddSeconds(2.3);
            while (DateTimeOffset.UtcNow < deadline) { healthApi.Frames.Enqueue(pixels.Frame with { Number = ++number, NativeSymbols = [] }); await Task.Delay(25); }
            Check(enumerations == 1 && source.ReadDiagnostics().Frames > 30,
                "continuous verified frames avoid repeated global enumeration while exclusive startup identity verification remains required");
            await Until(() => Volatile.Read(ref enumerations) >= 2);
            await Until(() => source.Timings.Snapshot().Stages.ContainsKey("health.enumerate"));
            Check(source.Timings.Snapshot().Stages["health.enumerate"].MaximumMs >= 70,
                "idle stream falls back to measured full identity check without parallel SDK calls or relaxing bad-frame validation");
            healthApi.Online = false; await Until(() => source.Failure.Length != 0);
            Check(source.Failure.Contains("ObservationConnectionException"), "idle transport loss still faults explicitly for controlled automatic recovery");
        }
    }
}
