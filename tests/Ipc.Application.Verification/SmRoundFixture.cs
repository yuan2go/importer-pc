using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Platform;

internal static class SmRoundFixture
{
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Action<string, string>> VehiclePeers = new();
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ParcelRuntime, Func<CapabilityBinding?>> bindings = new();
    internal static void Register(ParcelRuntime app, BusinessLaunch launch, ParcelConfiguration seed)
    {
        var file = Path.Combine(launch.DataRoot, seed.Mode.ToString(), seed.StationId, seed.ApplicationId, "configuration.json");
        bindings.Add(app, () => ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(File.ReadAllText(file)).Effective.Wcs);
    }
    // An explicit synthetic physical vehicle transition, never inferred from
    // a changed barcode or a successful request. No protocol request is replayed.
    public static async Task NextVehicleAsync(ParcelRuntime app, string position)
    {
        var s = await app.SnapshotAsync();
        // Operator snapshots intentionally remove editable connection parameters.
        // Use this fixture's own persisted configuration, never change authority
        // or production redaction just to move its synthetic RCS vehicle.
        var binding = bindings.TryGetValue(app, out var owned) ? owned() : s.Configuration.Effective.Wcs;
        var code = binding?.Parameters.GetValueOrDefault(position + "-bcr-code");
        if (binding?.Contract != RcsRequestPolicy.Contract)
        {
            if (s.Positions!.Single(p => p.Id == position).PlacementRemovalOperation is not null) await ConfirmRemovedAsync(app, position);
            if (!app.EmitReferencePresenceAt(position, TrayPresence.Absent)) throw new InvalidOperationException("Reference fixture needs an explicit qualified physical source");
            await CameraRoundHarness.Until(async () => (await app.SnapshotAsync()).Positions!.Single(p => p.Id == position).CurrentRoundId is null);
            return;
        }
        if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("Unconfigured camera code is a disabled lane, not a manual fallback");
        var vehicle = "CAR-" + Wire.Id();
        if (CameraRoundHarness.RoundPeer.Peers.TryGetValue(binding!.Target, out var peer))
        {
            var lane = s.Positions!.Single(p => p.Id == position);
            var requestId = s.Rounds.SingleOrDefault(r => r.Id == lane.CurrentRoundId) is { AttemptStarted: true } round ? round.ProtocolRequestId :
                lane.Arrival?.TargetOperation is { } target ? (await app.OperationAsync(target))?.Wcs?.Request.IntegrationRequest?.RequestId : null;
            if (requestId is not null)
                await CameraRoundHarness.Until(() => Task.FromResult(peer.RemoteBindings.Any(x => x.Request == requestId)));
            peer.Vehicles[code] = vehicle;
        }
        else if (VehiclePeers.TryGetValue(binding.Target, out var setVehicle)) setVehicle(code, vehicle);
        else throw new InvalidOperationException("Fixture must explicitly advance its own RCS vehicle boundary");
        if (await CompletedHeartbeatAsync(app) != RcsHeartbeatResult.Received)
            throw new InvalidOperationException("Synthetic vehicle heartbeat failed for " + position);
        await CameraRoundHarness.Until(async () => (await app.SnapshotAsync()).Positions!.Single(p => p.Id == position).Arrival?.VehicleNo == vehicle);
        if (s.Devices?.Any(d => d.DeviceId == s.Positions!.Single(p => p.Id == position).ReaderDeviceId && d.IsValid(DateTimeOffset.UtcNow)) == true)
            await CameraRoundHarness.Until(async () => (await app.SnapshotAsync()).Positions!.Single(p => p.Id == position).Arrival?.CameraBoundaryReady == true);
    }
    internal static async Task<RcsHeartbeatResult> CompletedHeartbeatAsync(IStationRcsHeartbeat app)
    {
        var result = RcsHeartbeatResult.Busy;
        await CameraRoundHarness.Until(async () =>
        {
            result = await app.CheckRcsHeartbeatAsync(default);
            return result != RcsHeartbeatResult.Busy;
        });
        return result;
    }
    // A test-only explicit local enable command, after external reconciliation or
    // configuration. Guard rejections write no state; only the first acceptance
    // is persisted. Never retries a destination request or clears remote evidence.
    internal static async Task<BusinessReceipt> EnableAsync(ParcelRuntime app, string position)
    {
        BusinessReceipt? result = null;
        await CameraRoundHarness.Until(async () =>
        {
            await app.CheckRcsHeartbeatAsync(default);
            var snapshot = await app.SnapshotAsync(); var lane = snapshot.Positions!.Single(p => p.Id == position);
            result = await app.SetPositionEnabledAsync(new(Wire.Id(), snapshot.RuntimeId, position, lane.SupplyControl!.Revision, true), default);
            if (result.Status == "Accepted") return true;
            if (result.Status != "Conflict" && (lane.Arrival?.RecoveryReason is not null || lane.Arrival?.TargetOperation is not null ||
                !result.Reason.Contains("配置或维护正在进行") && !result.Reason.Contains("尚未确认RCS撤车")))
                throw new InvalidOperationException("Synthetic deliberate enable rejected: " + result.Reason);
            return false;
        });
        return result!;
    }
    // Deliberate operator removal through the real guarded command; never infer
    // a boundary from a changed test barcode or retry any external request.
    public static async Task ConfirmRemovedAsync(ParcelRuntime app, string position)
    {
        var first = await app.SnapshotAsync();
        var id = first.Positions!.Single(p => p.Id == position).CurrentRoundId;
        if (id is null) return;
        await CameraRoundHarness.Until(async () =>
        {
            var snapshot = await app.SnapshotAsync(); var current = snapshot.Positions!.Single(p => p.Id == position);
            if (current.CurrentRoundId is null) return true;
            if (current.CurrentRoundId != id) throw new InvalidOperationException("Fixture must not end a different round");
            if (current.PlacementRemovalOperation is null) throw new InvalidOperationException("Fixture needs qualified physical evidence instead of manual removal");
            return (await app.CommandAsync(new(Wire.Id(), snapshot.Revision, "ConfirmPlacementRemoval", position, current.PlacementRemovalOperation))).Status == "Persisted";
        });
    }
    // Explicit synthetic customer reconciliation, only called by scenarios that
    // have settled their peer. Never hide this inside NextVehicleAsync.
    public static async Task ReconcileRemoteAsync(ParcelRuntime app, string position, string evidence)
    {
        if (!(await app.ManagementModeStatusAsync()).Active) await ManagementModeFixture.Authorize(app);
        var s = await app.SnapshotAsync(); var lane = s.Positions!.Single(p => p.Id == position);
        if (lane.SupplyControl!.Mode != StationPositionMode.Disabled)
        {
            var disabled = await app.SetPositionEnabledAsync(new(Wire.Id(), s.RuntimeId, position, lane.SupplyControl.Revision, false), default);
            if (disabled.Status != "Accepted") throw new InvalidOperationException(disabled.Reason);
        }
        await ((IStationRcsHeartbeat)app).CheckRcsHeartbeatAsync(default);
        s = await app.SnapshotAsync(); lane = s.Positions!.Single(p => p.Id == position);
        var arrival = lane.Arrival!;
        var confirmed = await app.ConfirmRemoteRecoveryAsync(new(Wire.Id(), s.RuntimeId, position, arrival.Generation, evidence)
        { ExpectedControlRevision = lane.SupplyControl!.Revision, ExpectedTargetOperation = arrival.TargetOperation, ExpectedRecoveryToken = arrival.RecoveryToken }, default);
        if (confirmed.Status != "Accepted") throw new InvalidOperationException(confirmed.Reason);
        // Disablement releases the actual camera asynchronously. Its resource guard
        // remains authoritative after the reconciliation command has returned.
        var resources = (System.Collections.Concurrent.ConcurrentDictionary<string, byte>)typeof(ParcelRuntime)
            .GetField("maintainedResources", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(app)!;
        await CameraRoundHarness.Until(() => Task.FromResult(!resources.ContainsKey(lane.ReaderDeviceId)));
        await app.CheckRcsHeartbeatAsync(default);
        Console.WriteLine("PASS RECOVERY explicit synthetic external evidence recorded; original request not replayed");
    }
}
