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

internal sealed partial class ManualSupplyHarness : IAsyncDisposable
{
    public readonly CameraRoundHarness.RoundPeer Peer = new();
    public readonly BusinessLaunch Launch;
    public readonly ParcelConfiguration Config;
    public ManualFactory Factory = null!;
    public ParcelRuntime App = null!;
    public Func<IDisposable?>? RootOwnership { get; set; }
    public TimeProvider? StationClock { get; init; }
    public TimeProvider? RcsHeartbeatSchedule { get; init; }
    public Func<DeviceBinding, IControlledObservationSource>? CameraSource { get; init; }
    public ManualSupplyHarness(string workspace, string folder, bool deferred, int? maximumOperations = null, RunMode mode = RunMode.Production)
    {
        var seed = Wire.Decode<ParcelConfiguration>(File.ReadAllText(Path.Combine(workspace, "tests/Ipc.Application.Verification/sportmaster.synthetic.json")));
        var readers = seed.Topology!.Readers.Select((r, i) => r with
        {
            Driver = "hikrobot-mvs-reader",
            Parameters = deferred ? new() : new()
            { ["motion.still-ms"] = "0", ["device.ip"] = "192.0.2." + (21 + i), ["device.serial"] = "SYNTH-OFFLINE-" + i, ["entity.mode"] = "read-result", ["acquisition.trigger"] = "off", ["code.encoding"] = "utf-8" }
        }).ToArray();
        var wcs = new CapabilityBinding("integration", "sportmaster-rcs", "1.0.0", seed.Wcs!.InstanceId, Peer.Endpoint, "SPORTMASTER-RCS-SORTER-v1", new()
        {
            ["zone-id"] = "71",
            ["project-id"] = "83",
            ["heartbeat-interval-ms"] = "3600000",
            ["left-bcr-code"] = "MANUAL-LEFT",
            ["right-bcr-code"] = "MANUAL-RIGHT"
        });
        Config = seed with
        {
            MaximumOperations = maximumOperations ?? seed.MaximumOperations,
            Mode = mode,
            Reader = readers[0],
            Topology = seed.Topology with { Readers = readers },
            Wcs = wcs,
            Login = null,
            DeferredConnections = deferred ? readers.Select(r => r.DeviceId).ToArray() : []
        };
        var config = Path.Combine(folder, "config"); Directory.CreateDirectory(config);
        Wire.AtomicWrite(Path.Combine(config, "business.json"), Config);
        Launch = new(config, Path.Combine(folder, "data"), null, null);
    }
    public async Task StartAsync(bool ready = true, string? rcsImplementationFingerprint = null)
    {
        Factory = new(Launch) { CameraSource = CameraSource, RcsHeartbeatSchedule = RcsHeartbeatSchedule };
        if (rcsImplementationFingerprint is not null) Factory.RcsImplementationFingerprint = rcsImplementationFingerprint;
        App = new(Launch, new SportmasterFlow(), Factory) { RuntimeIdentityPreflight = () => { }, AcquireRootOwnership = RootOwnership };
        if (StationClock is not null) App.StationTime = StationClock;
        try { await App.StartAsync(default); }
        catch (Exception error) { Console.WriteLine("ManualHarnessStartFailure=" + error); throw; }
        SmRoundFixture.Register(App, Launch, Config);
        if (ready) await CameraRoundHarness.Until(async () => (await App.SnapshotAsync()).Positions!.All(p => p.SupplyControl?.Mode == StationPositionMode.Disabled || p.Arrival?.Confirmed == true));
    }
    public async Task NextVehicleAsync(string position = "left", string? vehicle = null)
    {
        if (vehicle is null) { await SmRoundFixture.NextVehicleAsync(App, position); return; }
        var code = Config.Wcs!.Parameters[position + "-bcr-code"];
        Peer.Vehicles[code] = vehicle;
        if (await SmRoundFixture.CompletedHeartbeatAsync(App) != RcsHeartbeatResult.Received)
            throw new InvalidOperationException("Synthetic vehicle heartbeat failed for " + position);
        await CameraRoundHarness.Until(async () => (await App.SnapshotAsync()).Positions!.Single(p => p.Id == position).Arrival is { Confirmed: true } arrival && arrival.VehicleNo == vehicle);
        if (Factory.Cameras.TryGetValue(Config.Topology!.Positions.Single(p => p.Id == position).ReaderDeviceId, out var source) && source.Epoch.Length > 0 && (await App.SnapshotAsync()).Devices!.Any(d => d.DeviceId == source.DeviceId && d.IsValid(DateTimeOffset.UtcNow)))
            await CameraRoundHarness.Until(async () => (await App.SnapshotAsync()).Positions!.Single(p => p.Id == position).Arrival?.CameraBoundaryReady == true);
    }
    public async Task<SubmitParcelBarcode> Command(string position, string code, ParcelBarcodeInputKind kind = ParcelBarcodeInputKind.Keyboard)
    {
        var s = await App.SnapshotAsync();
        return new(Wire.Id(), s.RuntimeId, s.Configuration.Revision, position, code, kind,
            s.Inputs?.SingleOrDefault(i => i.PositionId == position)?.Observation.Id, s.Positions!.Single(p => p.Id == position).CurrentOperation)
        { ExpectedRoundId = s.Positions!.Single(p => p.Id == position).CurrentRoundId, ExpectedArrivalGeneration = s.Positions!.Single(p => p.Id == position).Arrival?.Generation, ExpectedPlacementBoundary = s.Positions!.Single(p => p.Id == position).Arrival?.PlacementBoundary };
    }
    public async ValueTask DisposeAsync() { try { if (App is not null) await App.DisposeAsync(); } finally { await Peer.DisposeAsync(); } }

    public sealed class ManualFactory(BusinessLaunch launch) : IParcelCapabilityFactory
    {
        readonly ParcelCapabilityFactory validation = new(launch);
        public Func<DeviceBinding, IControlledObservationSource>? CameraSource { get; init; }
        public TimeProvider? RcsHeartbeatSchedule { get; init; }
        public bool RcsOffline;
        public Func<CancellationToken, Task>? BeforeHeartbeatIntent;
        public Action<StationHeartbeatIntent, StationHeartbeatConfirmation, Task>? HeartbeatCompleting;
        public bool FailDisposal { get; set; }
        public bool FailPreparation { get; set; }
        public string RcsImplementationFingerprint { get; set; } = "synthetic-manual-rcs-implementation";
        public int CreateCalls { get; private set; }
        public readonly Dictionary<string, SilentCamera> Cameras = [];
        public Ipc.Integrations.SportmasterRcs.SportmasterRcsTaskService Rcs { get; private set; } = null!;
        public ParcelConfiguration Normalize(ParcelConfiguration c) => validation.Normalize(c);
        public void Validate(ParcelConfiguration c) => validation.ValidateStructure(c);
        public void ValidateStructure(ParcelConfiguration c) => validation.ValidateStructure(c);
        public CapabilityCatalog Catalog() => validation.Catalog();
        public CapabilityRequirements Requirements(CapabilityBinding b) => validation.Requirements(b);
        public bool MatchesOriginalResponse(FrozenRequest request, StageReply reply) => validation.MatchesOriginalResponse(request, reply);
        public ParcelPorts Create(ParcelConfiguration c)
        {
            CreateCalls++;
            var readers = new Dictionary<string, IControlledObservationSource>();
            foreach (var reader in ParcelBindings.Readers(c))
            {
                if (ParcelConnectionSetup.IsDeferred(c, reader.DeviceId)) readers.Add(reader.DeviceId, new DeferredObservationSource(reader.DeviceId));
                else if (CameraSource is not null) readers.Add(reader.DeviceId, CameraSource(reader));
                else { var source = new SilentCamera(reader.DeviceId); readers.Add(reader.DeviceId, source); Cameras.Add(reader.DeviceId, source); }
            }
            var wcs = Rcs = new Ipc.Integrations.SportmasterRcs.SportmasterRcsTaskService(c.Wcs!); wcs.ConfigureRuntime(c);
            if (RcsHeartbeatSchedule is { } schedule) wcs.HeartbeatScheduleForVerification = schedule;
            return new(readers[c.Reader.DeviceId], null, CameraSource is null ? new RcsHealth(wcs, this) : wcs, null,
                new Dictionary<string, string> { [wcs.InstanceId] = RcsImplementationFingerprint }, Readers: readers);
        }
        public ValueTask DisposeAsync() => FailDisposal ? ValueTask.FromException(new IOException("synthetic factory still owns resources")) : validation.DisposeAsync();
    }
    sealed class RcsHealth(Ipc.Integrations.SportmasterRcs.SportmasterRcsTaskService inner, ManualFactory owner) : IWcsPort, IWcsRequestPreparer, IWcsDispatchResources, IStationHeartbeatControl, IWcsHeartbeat
    {
        sealed class ObservedOwner(IStationHeartbeatOwner runtime, ManualFactory factory) : IStationHeartbeatOwner
        {
            public async Task<StationHeartbeatIntent?> BeginHeartbeatAsync(long id, CancellationToken token)
            {
                if (factory.BeforeHeartbeatIntent is { } before) await before(token);
                return await runtime.BeginHeartbeatAsync(id, token);
            }
            public Task CompleteHeartbeatAsync(StationHeartbeatIntent intent, StationHeartbeatConfirmation confirmation)
            {
                var completion = runtime.CompleteHeartbeatAsync(intent, confirmation);
                factory.HeartbeatCompleting?.Invoke(intent, confirmation, completion);
                return completion;
            }
        }
        public void SetHeartbeatOwner(IStationHeartbeatOwner runtime) => inner.SetHeartbeatOwner(new ObservedOwner(runtime, owner));
        public void RefreshHeartbeat() => inner.RefreshHeartbeat();
        public Task<RcsHeartbeatResult> SendHeartbeatAsync(CancellationToken token) => inner.SendHeartbeatAsync(token);
        public WcsDispatchProgress DispatchProgress => inner.DispatchProgress;
        public string InstanceId => inner.InstanceId;
        public Task StartAsync(CancellationToken t) => inner.StartAsync(t);
        public async Task<CapabilityHealth> HealthAsync(CancellationToken t) { var h = await inner.HealthAsync(t); return owner.RcsOffline ? h with { Ready = false } : h; }
        public Task ReconnectAsync(CancellationToken t) => inner.ReconnectAsync(t);
        public Task<StageReply> ResolveSlotAsync(FrozenRequest r, CancellationToken t) => inner.ResolveSlotAsync(r, t);
        public Task<IWcsDispatchPermit> ReserveDispatchAsync(FrozenRequest r, CancellationToken t) => inner.ReserveDispatchAsync(r, t);
        public Task<StageReply?> QueryAsync(FrozenRequest r, CancellationToken t) => inner.QueryAsync(r, t);
        public IntegrationRequestIdRange? GetRequestIdRange(CapabilityBinding b) => inner.GetRequestIdRange(b);
        public bool UsesAutomaticRequestIds => inner.UsesAutomaticRequestIds;
        public PreparedIntegrationRequest PrepareRequest(FrozenRequest r, long s) => owner.FailPreparation ? throw new InvalidDataException("synthetic preparation failure") : inner.PrepareRequest(r, s);
        public Task StopAsync(CancellationToken t) => inner.StopAsync(t);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
    public sealed class SilentCamera(string device) : IControlledObservationSource, IOriginalFrameSource, IProductionArrivalSource
    {
        public string DeviceId => device;
        public string Epoch => epoch;
        public string ConfirmationSource => "synthetic-disconnected";
        ProductionArrivalCapture? arrival;
        public Task SetArrivalAsync(ProductionArrivalCapture boundary, CancellationToken token) { token.ThrowIfCancellationRequested(); arrival = boundary; return Task.CompletedTask; }
        string epoch = ""; Func<Observation, bool>? receive;
        Action<DeviceHealthConfirmation>? publishHealth;
        long sequence;
        readonly Dictionary<string, byte[]> frames = [];
        public Task StartControlledAsync(string registeredEpoch, Func<Observation, bool> accept, Action<DeviceHealthConfirmation> health, CancellationToken t)
        { epoch = registeredEpoch; receive = accept; publishHealth = health; sequence = 0; health(new(device, epoch, DeviceHealth.Disconnected, DateTimeOffset.UtcNow, null, "synthetic disconnected camera")); return Task.CompletedTask; }
        public void ConfirmConnected() => publishHealth!(new(device, epoch, DeviceHealth.Ready, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), "synthetic qualified source"));
        public bool Read(string[] codes, TrayPresenceEvidence? presence = null, DateTimeOffset? observedAt = null) => Deliver(Capture(codes, presence, observedAt));
        public bool Deliver(Observation observation) => receive!(observation);
        public Observation Capture(string[] codes, TrayPresenceEvidence? presence = null, DateTimeOffset? observedAt = null)
        {
            var id = Wire.Id();
            var now = DateTimeOffset.UtcNow; var capturedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            var at = observedAt ?? now; var age = Math.Max(0, (now - at).TotalSeconds);
            frames[id] = Enumerable.Repeat(unchecked((byte)(sequence + 1)), 256).ToArray();
            return new(id, device, epoch, id, Interlocked.Increment(ref sequence), "round." + id,
                presence is null ? "Read" : "Presence", codes, null, at)
            { TrayPresence = presence, ArrivalGeneration = arrival?.ArrivalGeneration, CaptureBoundaryId = arrival?.BoundaryId, CaptureTicks = capturedTicks - (long)(age * System.Diagnostics.Stopwatch.Frequency), FrameNumber = sequence };
        }
        public void EnableOriginalFrames() { }
        public Action? BeforeRetainOriginalFrame { get; set; }
        public IOriginalFrameLease RetainOriginalFrame(AcquisitionIdentity identity)
        {
            BeforeRetainOriginalFrame?.Invoke();
            return frames.TryGetValue(identity.SourceEventId, out var pixels)
                ? new Frame(pixels) : throw new InvalidOperationException("Disconnected synthetic camera has no frame");
        }
        sealed class Frame(byte[] pixels) : IOriginalFrameLease
        {
            public int Width => 16; public int Height => 16;
            public ReadOnlyMemory<byte> Pixels => pixels;
            public void Dispose() { }
        }
        public void ReleaseOriginalFrame(AcquisitionIdentity identity) { }
        public void Emit() => receive!(new(Wire.Id(), device, epoch, Wire.Id(), 1, "camera." + Wire.Id(), "Read", ["CAMERA-OFFLINE"], null, DateTimeOffset.UtcNow) { ArrivalGeneration = arrival?.ArrivalGeneration, CaptureBoundaryId = arrival?.BoundaryId, CaptureTicks = System.Diagnostics.Stopwatch.GetTimestamp() });
        public Func<Task>? StopGate { get; set; }
        public Task StopAsync(CancellationToken t) => StopGate?.Invoke() ?? Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
