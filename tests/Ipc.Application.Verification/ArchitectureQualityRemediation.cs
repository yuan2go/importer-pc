using System.Diagnostics;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Application.DirectPlc;
using Ipc.Assembly;
using Ipc.Platform;

// Real runtime, SQLite, management service and loopback TCP. Faults are confined to
// synthetic adapters or existing internal durability boundaries, never a DB substitute.
static partial class ArchitectureQualityRemediation
{
    static void Check(bool condition, string message)
    { if (!condition) throw new Exception("FAIL AQA01: " + message); Console.WriteLine("PASS AQA01: " + message); }
    static ParcelConfiguration Config(string workspace, string id) => Wire.Decode<ParcelConfiguration>(File.ReadAllText((id == "sportmaster" ? Path.Combine(workspace, "tests", "Ipc.Application.Verification", "sportmaster.synthetic.json") : Path.Combine(workspace, "config", id, "business.json"))));
    static BusinessLaunch Launch(string path) => new(path, Path.Combine(path, "data"), null, null);
    static string DirectoryFor(string path, ParcelConfiguration c) => Path.Combine(path, "data", c.Mode.ToString(), c.StationId, c.ApplicationId);
    static async Task<ParcelRuntime> Open(ParcelConfiguration c, string path, Func<ParcelCapabilityFactory, IParcelCapabilityFactory>? wrap = null)
    {
        Directory.CreateDirectory(path); ExtensionStore.AtomicWrite(Path.Combine(path, "business.json"), c);
        var launch = Launch(path); var inner = new ParcelCapabilityFactory(launch);
        var app = new ParcelRuntime(launch, c.ApplicationId == "sportmaster" ? new SportmasterFlow() : new DirectPlcFlow(), wrap?.Invoke(inner) ?? inner);
        try { await app.StartAsync(default); return app; } catch { await app.DisposeAsync(); throw; }
    }
    static async Task<ParcelSnapshot> Wait(ParcelRuntime app, Func<ParcelSnapshot, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        while (DateTimeOffset.UtcNow < deadline)
        { var s = await app.SnapshotAsync().WaitAsync(TimeSpan.FromSeconds(2)); if (predicate(s)) return s; await Task.Delay(20); }
        throw new TimeoutException(Wire.Encode(await app.SnapshotAsync()));
    }
    static async Task<BusinessReceipt> Command(ParcelRuntime app, string kind, string? owner = null, string? value = null, bool drain = false)
    {
        for (int n = 0; n < 100; n++)
        {
            var s = await app.SnapshotAsync();
            var r = await app.CommandAsync(new(Wire.Id(), s.Revision, kind, owner, value));
            if (r.Status == "Conflict" || drain && r.Status == "Rejected" && r.Reason == "Unsupported command or an application guard is closed")
            { await Task.Delay(20); continue; } // Explicit pre-I/O rejection only.
            return r;
        }
        throw new TimeoutException("Command CAS did not settle");
    }
    static CapabilityBinding Binding(string kind) => new(kind, "reference-" + kind, "1.0.0", "aqa." + kind,
        "reference://aqa/" + kind, "PARCEL-REFERENCE-v1", []);
    public static async Task Run(string workspace, string root)
    {
        await ArchiveRollback(workspace, Path.Combine(root, "archive-rollback"));
        await ReceiptCommandBoundaries(workspace, Path.Combine(root, "receipt-commands"));
        await ExpiredWeight(workspace, Path.Combine(root, "expired-weight"));
        foreach (var boundary in new[] { "AfterAbandonedDurable", "AfterImageReleaseDurable", "AfterContinuationAdmitted", "AfterArchiveCommit" })
            await CommandCrash(workspace, Path.Combine(root, boundary), boundary);
        Console.WriteLine("PASS AQA01 COMPLETE");
    }
    static async Task ExpiredWeight(string workspace, string path)
    {
        var c = Config(workspace, "direct-plc") with { Weight = new(WeightSource.Measured, WeightUnit.Kg, 3, MaximumAgeMs: 500), Scale = Binding("weight"), WeightValidity = WeightValidity.UntilDispatch };
        await using var app = await Open(c, path);
        app.EmitReference("expired-weight", "123", "weight-source");
        await Wait(app, s => s.Operations.FirstOrDefault()?.State == ParcelState.WaitingWeight);
        Check((await Command(app, "Pause")).Status == "Persisted", "pause before associating original weight");
        app.EmitReferenceWeight(new(Wire.Id(), "expired-weight", c.Scale!.Target, 2.345m, WeightUnit.Kg, 3, MeasurementQuality.Valid, true, DateTimeOffset.UtcNow));
        var s = await Wait(app, x => x.Operations.Single().Weight is not null); var original = s.Operations.Single().Weight;
        await Task.Delay(c.Weight.MaximumAgeMs + 80);
        s = await app.SnapshotAsync();
        Check(s.Operations.Single().Weight == original && s.Operations.Single().Plc is null && !s.Availability!.Resume && (await Command(app, "Resume")).Status == "Rejected",
            "UntilDispatch expired same-parcel weight remains original evidence and prevents PLC/Resume; recovery fixture policy does not bypass this guard");
    }
    public static async Task CrashChild(string workspace, string path, string boundary)
    {
        if (boundary.StartsWith("ReceiptQuery", StringComparison.Ordinal)) { await ReceiptQueryChild(workspace, path, boundary); return; }
        if (boundary is not ("AfterAbandonedDurable" or "AfterImageReleaseDurable" or "AfterContinuationAdmitted" or "AfterArchiveCommit"))
            throw new ArgumentException("Unsupported current command boundary");
        var c = Config(workspace, boundary == "AfterArchiveCommit" ? "sportmaster" : "direct-plc");
        if (c.ApplicationId == "direct-plc") c = c with { Weight = new(WeightSource.Measured, WeightUnit.Kg, 3), Scale = Binding("weight"), Images = new(Binding("camera"), null) };
        var app = await Open(c, path);
        var password = Environment.GetEnvironmentVariable("IPC_AQA01_FIXTURE_PASSWORD") ?? throw new InvalidOperationException("Missing isolated fixture credential");
        await app.ConfigureManagementPasswordAsync(password); Check(await app.EnterManagementModeAsync(password), "child uses real management service");
        string kind; string? owner;
        {
            app.EmitReference("crash-parcel", "777", "crash-source");
            var s = await Wait(app, x => boundary == "AfterArchiveCommit" ? x.Operations.FirstOrDefault()?.State == ParcelState.SlotResolved : x.Operations.FirstOrDefault()?.Capture?.State == StageState.Accepted);
            owner = s.Operations.Single().Id; await Command(app, "Pause");
            kind = boundary == "AfterArchiveCommit" ? "ArchiveHistory" : boundary == "AfterContinuationAdmitted" ? "ContinuePrepared" : "AbandonUnsubmitted";
            if (kind == "ContinuePrepared")
            {
                Check(app.EmitReferenceWeight(new(Wire.Id(), "crash-parcel", c.Scale!.Target, 2.345m, WeightUnit.Kg, 3, MeasurementQuality.Valid, true, DateTimeOffset.UtcNow)), "same-entity weight enters real measurement path");
                await Wait(app, x => x.Operations.Single().Weight is not null); await Command(app, "Resume");
            }
            if (kind == "ArchiveHistory") { owner = null; await Wait(app, x => x.Availability?.Configure == true); }
        }
        app.Boundary = point => { if (point == boundary) Environment.Exit(77); };
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var before = await app.SnapshotAsync(); var command = new BusinessCommand(Wire.Id(), before.Revision, kind, owner, "AQA01 synthetic inspected original");
            File.WriteAllText(Path.Combine(path, "command.json"), Wire.Encode(command));
            var receipt = await app.CommandAsync(command);
            if (receipt.Status == "Conflict" || receipt.Status == "Rejected" && (receipt.Reason == "Unsupported command or an application guard is closed" || receipt.Reason.StartsWith("Current resource health")))
            { await Task.Delay(20); continue; }
            throw new Exception("Durability boundary not reached: " + boundary + "; " + Wire.Encode(receipt));
        }
        throw new TimeoutException("Crash command pre-I/O guard did not settle");
    }
    static async Task CommandCrash(string workspace, string path, string boundary)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        var password = "Aqa01-" + Wire.Id(); psi.Environment["IPC_AQA01_FIXTURE_PASSWORD"] = password;
        foreach (var arg in new[] { typeof(ArchitectureQualityRemediation).Assembly.Location, workspace, "--aqa01-crash-child", path, boundary }) psi.ArgumentList.Add(arg);
        using var child = Process.Start(psi)!; var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        catch { child.Kill(true); throw; }
        Directory.CreateDirectory(path); File.WriteAllText(Path.Combine(path, "child.stdout.log"), await stdout); File.WriteAllText(Path.Combine(path, "child.stderr.log"), await stderr);
        Check(child.ExitCode == 77, "actual process crash at " + boundary + ": " + await stderr);
        var c = Wire.Decode<ParcelConfiguration>(File.ReadAllText(Path.Combine(path, "business.json"))); var command = Wire.Decode<BusinessCommand>(File.ReadAllText(Path.Combine(path, "command.json")));
        BusinessReceipt original;
        using (var repo = new ParcelRepository(DirectoryFor(path, c), c.ApplicationId))
        {
            original = repo.PriorCommand(command) ?? throw new Exception("Durable business state has no command identity");
            Check(original.Status == "Persisted", "command identity survives atomic local commit or interrupted cross-resource action");
        }
        await using var app = await Open(c, path);
        Check(await app.CommandAsync(command) == original, "same-content replay returns exact stored receipt after restart: " + boundary);
        Check((await app.CommandAsync(command with { Value = "changed" })).Status == "Rejected", "same ID changed content rejected before revision or guard: " + boundary);
        var snapshot = await app.SnapshotAsync();
        if (boundary == "AfterArchiveCommit") Check((await app.HistoryAsync()).Items.Single().Archived, "archive and command identity share one committed transaction");
        else
            Check(snapshot.Operations.Single().Plc is null && (boundary == "AfterContinuationAdmitted" ? snapshot.Operations.Single().RecoveryRequired : snapshot.Operations.Single().State == ParcelState.Abandoned && snapshot.Operations.Single().ImageReleased),
                "replay never creates PLC; recovery retains explicit inspection or completes durable image cleanup");
    }
}
