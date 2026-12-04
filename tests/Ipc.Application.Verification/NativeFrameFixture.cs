using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Platform;

static partial class SportmasterRcs
{
    internal static async Task VerifyNativeConfigurationRefusal()
    {
        var parameters = new Dictionary<string, string> { ["device.ip"] = "192.0.2.10", ["device.serial"] = "SYNTH-NATIVE" };
        var binding = new DeviceBinding("native", BundledMvs.ReaderImplementation, "camera", "1") { Parameters = parameters };
        foreach (var ignore in new[] { false, true })
        {
            var api = new NativeFrameApi(binding) { FailConfigure = !ignore, IgnoreConfigure = ignore };
            await using var camera = new MvsAcquisition(new(binding.DeviceId, binding.DeviceId, parameters), api, _ => new CancellationTokenSource());
            try { await camera.StartControlledAsync(Wire.Id(), _ => true, _ => { }, default); }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                Check(!api.Calls.Contains("start") && api.Calls.TakeLast(3).SequenceEqual(["close", "destroy", "finalize"]),
                    "rejected or ineffective native settings refuse acquisition and release their owner");
                continue;
            }
            throw new InvalidOperationException("Rejected native camera parameters allowed acquisition");
        }
    }

    sealed class NativeFrameFactory(BusinessLaunch launch, ParcelConfiguration expected, NativeFrameApi api) : IParcelCapabilityFactory
    {
        readonly ParcelCapabilityFactory inner = new(launch, BusinessCompatibility.Read(typeof(SportmasterFlow).Assembly));
        public MvsAcquisition? Source;
        public TimeProvider? RequestClock;
        public ParcelConfiguration Normalize(ParcelConfiguration c) => inner.Normalize(c);
        public void ValidateStructure(ParcelConfiguration c) => inner.ValidateStructure(c);
        public void Validate(ParcelConfiguration c)
        {
            if (c.Mode != RunMode.Simulation || Wire.Encode(c) != Wire.Encode(inner.Normalize(expected))) throw new InvalidOperationException("Exact isolated Simulation fixture only");
            inner.ValidateStructure(c);
        }
        public ParcelPorts Create(ParcelConfiguration c)
        {
            Validate(c);
            var mapped = c.Topology!.Readers.Select(r => r with { Driver = "manual", Parameters = null }).ToArray();
            var reference = c with { Reader = mapped.Single(r => r.DeviceId == c.Reader.DeviceId), Topology = c.Topology with { Readers = mapped } };
            var ports = new P0SimulationFactory(launch).Create(reference);
            if (RequestClock is { } clock) ((Ipc.Integrations.SportmasterRcs.SportmasterRcsTaskService)ports.Wcs!).RequestTimeForVerification = clock;
            var readers = new Dictionary<string, IControlledObservationSource>(ports.Readers!);
            readers[c.Reader.DeviceId].DisposeAsync().AsTask().GetAwaiter().GetResult();
            Source = new(new(c.Reader.DeviceId, c.Reader.DeviceId, c.Reader.Parameters!), api,
                serial => new ResourceLease(Path.Combine(launch.DataRoot, "simulation-leases"), ["device:hikrobot-gige:" + serial]));
            readers[c.Reader.DeviceId] = Source;
            var hashes = new Dictionary<string, string>(ports.ImplementationHashes) { [c.Reader.DeviceId] = Wire.FileHash(typeof(BundledMvs).Assembly.Location) };
            return ports with { Reader = Source, Readers = readers, ImplementationHashes = hashes };
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
    sealed class NativeFrameApi(DeviceBinding binding) : IMvsApi
    {
        readonly ConcurrentQueue<(CameraRoundHarness.RoundPixels Pixels, uint Number)> waiting = new();
        public List<string> Calls = [];
        public int Released;
        public int OpenAttempts, OpenFailures, StopAttempts, DestroyAttempts;
        public bool FailConfigure, IgnoreConfigure;
        public volatile bool Discovered = true;
        public volatile bool FailStop, FailDestroy;
        nint buffer;
        public bool HasFrame { get; private set; }
        public void Enqueue(CameraRoundHarness.RoundPixels pixels, uint number) => waiting.Enqueue((pixels, number));
        public void Initialize() => Calls.Add("initialize");
        public MvsDevice[] Enumerate() => Discovered ? [new(binding.Parameters!["device.ip"], binding.Parameters["device.serial"], "SYNTHETIC", "SYNTHETIC", [])] : [];
        public void Create(MvsDevice d) => Calls.Add("create");
        public void Open() { Calls.Add("open"); Interlocked.Increment(ref OpenAttempts); if (Interlocked.Decrement(ref OpenFailures) >= 0) throw new IOException("Synthetic camera busy"); }
        uint trigger = 1, acquisition;
        public uint EnumValue(string key) => key == "PixelFormat" ? MvidNative.Mono8 : key == "AcquisitionMode" ? acquisition : trigger;
        public void SetEnumValue(string key, uint value) { Calls.Add("set:" + key + "=" + value); if (FailConfigure) throw new IOException("Synthetic camera write failure"); if (IgnoreConfigure) return; if (key == "TriggerMode") trigger = value; else if (key == "AcquisitionMode") acquisition = value; else throw new Exception("Unexpected camera write"); }
        public long PayloadSize() => 8388608;
        public void ConfigureBuffers(uint count, uint strategy = 0) { }
        public void ClearBuffers()
        {
            if (HasFrame) throw new InvalidOperationException("SDK clear must follow actual borrowed-frame release");
            while (waiting.TryDequeue(out _)) { }
        }
        public void Start() => Calls.Add("start");
        public MvsFrame? Acquire()
        {
            if (!waiting.TryDequeue(out var next)) { Thread.Sleep(5); return null; }
            if (HasFrame) throw new Exception("Native frame loan leaked");
            buffer = Marshal.AllocHGlobal(next.Pixels.Data.Length); Marshal.Copy(next.Pixels.Data, 0, buffer, next.Pixels.Data.Length); HasFrame = true;
            return new(buffer, (uint)next.Pixels.Width, (uint)next.Pixels.Height, MvidNative.Mono8, (ulong)next.Pixels.Data.Length, next.Number, 0, 0)
            { NativeSymbols = next.Pixels.Symbols ?? [] };
        }
        public void Release() { if (!HasFrame) throw new Exception("Double native release"); Marshal.FreeHGlobal(buffer); HasFrame = false; Interlocked.Increment(ref Released); }
        public bool Connected() => Discovered;
        public void Stop() { Calls.Add("stop"); Interlocked.Increment(ref StopAttempts); if (FailStop) throw new IOException("MVS StopGrabbing failed: 0x80000214"); }
        public void Close() => Calls.Add("close");
        public void Destroy() { Calls.Add("destroy"); Interlocked.Increment(ref DestroyAttempts); if (FailDestroy) throw new IOException("MVS DestroyHandle failed: synthetic"); }
        public void Shutdown() => Calls.Add("finalize");
    }
}
