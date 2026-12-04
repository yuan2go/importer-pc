using System.Reflection;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Platform;

static partial class SportmasterRcs
{
    internal static async Task MvidPythonFlow(string workspace, string root, string[] args)
    {
        string Required(string key)
        {
            var index = Array.IndexOf(args, key);
            if (index < 0 || index == args.Length - 1) throw new ArgumentException("Required option: " + key);
            return args[index + 1];
        }

        var endpoint = Required("--rcs-endpoint");
        var ledger = Required("--rcs-ledger");
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "http" || !uri.IsLoopback ||
            !Path.IsPathFullyQualified(ledger) || !File.Exists(ledger))
            throw new InvalidDataException("The fixture requires an owned loopback endpoint and its existing SQLite ledger");
        if (uri.AbsolutePath == "/") endpoint = endpoint.TrimEnd('/') + "/rcs/sorter/api";
        Console.WriteLine("VerifierSource=" + typeof(SportmasterRcs).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion);
        var rcs = Binding(endpoint) with { Implementation = "sportmaster-rcs" };
        rcs.Parameters!["heartbeat-interval-ms"] = "1000";
        var c = HeartbeatConfiguration(workspace, rcs);
        var reader = c.Reader with
        {
            Driver = "hikrobot-mvs-reader",
            Parameters = new()
            {
                ["motion.still-ms"] = "0", ["device.ip"] = "192.0.2.11",
                ["device.serial"] = "SYNTH-MVID-LEFT",
                ["entity.mode"] = "read-result",
                ["reader.engine"] = "mvid-native",
                ["acquisition.trigger"] = "off",
                ["code.encoding"] = "utf-8"
            }
        };
        var all = c.Topology!.Readers.Select(r => r.DeviceId == c.Reader.DeviceId ? reader : r with
        {
            Driver = "hikrobot-mvs-reader",
            Parameters = new()
            { ["motion.still-ms"] = "0", ["device.ip"] = "192.0.2.12", ["device.serial"] = "SYNTH-MVID-RIGHT", ["entity.mode"] = "read-result", ["acquisition.trigger"] = "off" }
        }).ToArray();
        c = c with
        {
            Reader = reader,
            Topology = c.Topology with { Readers = all },
            Login = null,
            DeferredConnections = all.Where(r => r.DeviceId != reader.DeviceId).Select(r => r.DeviceId).ToArray()
        };
        var config = Path.Combine(root, "config"); Directory.CreateDirectory(config);
        Wire.AtomicWrite(Path.Combine(config, "business.json"), c);
        var launch = new BusinessLaunch(config, Path.Combine(root, "data"), null, null);
        var fake = new NativeFrameApi(reader);
        var factory = new NativeFrameFactory(launch, c, fake);
        await using var app = new ParcelRuntime(launch, new SportmasterFlow(), factory)
        {
            RuntimeIdentityPreflight = () =>
            {
                if (c.Mode != RunMode.Simulation) throw new InvalidOperationException("Simulation fixture only");
            }
        };
        SmRoundFixture.Register(app, launch, c);
        await app.StartAsync(default);
        await ManagementModeFixture.Authorize(app);
        Check((await app.ReadCameraPreviewAsync(reader.DeviceId, default)).Frame is null,
            "the management preview starts empty without adding an acquisition owner");
        var pixels = CameraRoundHarness.Barcode("SYNTH-READ-0001");

        // Await each native recognition and the next independently confirmed arrival.
        // Pipeline custody only (placement judgement off; covered by --sm-round-lifecycle).
        var count = 0;
        string? generation = null;
        foreach (var number in new uint[] { 1, 2, 5 })
        {
            // The Python peer schedules a new vehicle after each binding. Wait for
            // the real heartbeat to confirm it before delivering the next frame.
            var ready = await Wait(app, state =>
            {
                var lane = state.Positions!.Single(p => p.Id == "left");
                return lane.Admit && lane.Arrival is { Confirmed: true, CameraBoundaryReady: true } arrival && arrival.Generation != generation;
            });
            generation = ready.Positions!.Single(p => p.Id == "left").Arrival!.Generation;
            await app.ReadCameraPreviewAsync(reader.DeviceId, default); // Refresh preview demand after waiting for arrival.
            fake.Enqueue(pixels, number);
            count++;
            await Wait(app, state => state.Operations.Length == count && state.Operations.All(o => o.State == ParcelState.SlotResolved));
        }
        Check(fake.Calls.Contains("set:TriggerMode=0") && fake.Calls.Contains("set:AcquisitionMode=2") && fake.Calls.IndexOf("set:AcquisitionMode=2") < fake.Calls.IndexOf("start"), "native reader configures and verifies continuous acquisition before starting, without a customer trigger setting");
        var s = await Wait(app, state => state.Operations.Length == 3 && state.Operations.All(o => o.State == ParcelState.SlotResolved));
        Check(VerifyPythonLedger(ledger, s.Operations) && s.Operations.Select(o => o.AdmissionId).Distinct().Count() == 3,
            "native decoded frames through actual Application/SQLite and the RCS adapter: three identical codes remain three independent requests");
        Check(fake.Released == 3 && !fake.HasFrame,
            "native loans for all admitted results are released");
        var preview = await app.ReadCameraPreviewAsync(reader.DeviceId, default);
        Check(preview.Frame is { Width: <= 640, Height: <= 480 } frame && frame.DeviceId == reader.DeviceId && frame.Epoch == factory.Source!.Epoch,
            "Application exposes only the current existing acquisition epoch and bounded pixels to management");
        var frozen = s.Operations.ToDictionary(o => o.Id, o => Wire.Encode(o.Wcs!.Request));
        fake.Enqueue(new(new byte[200 * 100], 200, 100), 6);
        for (var i = 0; i < 100 && !factory.Source!.ConfirmationSource.Contains("emptyFrames=1"); i++) await Task.Delay(20);
        Check(factory.Source!.ConfirmationSource.Contains("emptyFrames=1"), "the selected blank frame actually reaches read completion before its no-request assertion");
        s = await app.SnapshotAsync();
        Check(s.Operations.Length == 3 && s.Operations.All(o => frozen[o.Id] == Wire.Encode(o.Wcs!.Request)), "blank video creates no request and original request bytes remain unchanged");
        await Task.Delay(3100);
        Check((await app.ReadCameraPreviewAsync(reader.DeviceId, default)).Frame is null, "Application refuses stale images even when a source retains its last frame");
        Check(VerifyPythonLedger(ledger, s.Operations), "Python ledger has no blank-frame request, replay or changed original after the empty frame");
        VerifyPythonLedgerRefusals(ledger, s.Operations, root);
        await app.StopAsync(default);
        Check((await app.SnapshotAsync()).Operations.All(o => o.OriginalFrame is { State: "Saved" } image &&
            image.RawSha256 == Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels.Data))) && factory.Source!.RetainedOriginalFrames == 0,
            "native acquisition path saves admitted original frames losslessly and drains raw-frame leases on stop");
        Check(fake.Calls.TakeLast(4).SequenceEqual(["stop", "close", "destroy", "finalize"]) && !fake.HasFrame,
            "controlled shutdown actually returns buffers and stops/closes/destroys/finalizes in order");
    }
}
