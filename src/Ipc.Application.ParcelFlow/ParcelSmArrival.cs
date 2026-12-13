using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime : IStationHeartbeatOwner, ISmRemoteRecovery
{
    internal TimeProvider HeartbeatTimeForVerification { get; set; } = TimeProvider.System;
    string SmHeartbeatConfiguration => Wire.Hash(Wire.Encode(positions.Keys.Select(p => SmHeartbeatPositionConfiguration(p)).ToArray()));
    string SmHeartbeatPositionConfiguration(string position, ParcelConfiguration? candidate = null)
    {
        var effective = candidate ?? Effective;
        return Wire.Hash(Wire.Encode(new
        {
            Target = effective.Wcs?.Target, effective.StationCode,
            Bcr = effective.Wcs?.Parameters.GetValueOrDefault(position + "-bcr-code")
        }));
    }
    bool SmHeartbeatChangeUnconfirmed(ParcelConfiguration candidate) => sm.Cycles.Values.Any(c => BlocksMembershipChange(c, candidate));
    bool BlocksMembershipChange(SmPositionCycle c, ParcelConfiguration candidate) =>
        (c.HeartbeatPending is not null || c.UncertainMembership is not null || c.HeartbeatMaintenanceLease) &&
        c.HeartbeatConfiguration != SmHeartbeatPositionConfiguration(c.PositionId, candidate);
    bool UsesSmArrival(string position) => definition.UsesStationHeartbeat(Effective);
    bool HeartbeatIncludes(string position) => PositionControl(position).Mode != StationPositionMode.Disabled;
    void StoreSmCycle(SmPositionCycle cycle, string reason)
    {
        repository!.Commit(null, reason, Wire.Encode(cycle), cycle: cycle);
        sm.Cycles[cycle.PositionId] = cycle;
        if (cycle.RecoveryReason is not null) CloseCameraWindow(cycle.PositionId);
        WriteRuntimeLog("小车到位", reason, cycle);
    }
    void CloseCameraWindow(string position)
    {
        var device = positions[position].ReaderDeviceId;
        if (sm.ArrivalCaptures.TryGetValue(device, out var capture))
            sm.ArrivalCaptures[device] = capture with { Window = default };
    }
    void RevokeArrival(string position)
    {
        sm.ArrivalConfirmations.Remove(position);
        CloseCameraWindow(position);
    }
    void BindSmHeartbeat(ICapabilityPort? port)
    {
        sm.RequiresArrivalCapture = definition.UsesArrivalRounds && definition.UsesStationHeartbeat(Effective);
        if (definition.UsesArrivalRounds && port is IStationHeartbeatControl control) control.SetHeartbeatOwner(this);
    }
    void RefreshSmHeartbeat() { if (ports?.Wcs is IStationHeartbeatControl control) control.RefreshHeartbeat(); }
    bool SmMembershipConfirmed(string position, bool included) => sm.MembershipConfirmations.TryGetValue(position, out var confirmation) &&
        confirmation == (PositionControl(position).Revision, included);
    bool SmArrivalConfirmed(string position) => PositionSupplyEnabled(position) && SmMembershipConfirmed(position, true) &&
        sm.ArrivalConfirmations.TryGetValue(position, out var vehicle) && vehicle.VehicleNo == SmCycle(position).VehicleNo &&
        vehicle.Window.IsFresh(HeartbeatTimeForVerification);
    string? SmTargetBlock(string position, string? exceptOperation = null, bool debug = false)
    {
        if (!UsesSmArrival(position)) return null;
        if (!PositionHasRcsCode(position)) return "本位相机编码未配置，保持停用；填写后可启用。";
        var cycle = SmCycle(position);
        if (cycle.RecoveryReason is not null) return cycle.RecoveryReason;
        if (cycle.TargetOperation is { } target && target != exceptOperation)
            return CurrentRound(position)?.OperationId == target ? "本件已请求格口，请先取下包裹结束本件，勿重复提交。" :
                "RCS 尚未确认前一件的格口绑定。本位暂停发送，请停用本位并联系维护确认该请求已绑定或已取消。";
        if (debug && CurrentRound(position)?.OperationId is { } production && production != exceptOperation)
            return "本位生产请求尚未结束；请先处理本位原责任，再明确接管调试。";
        if (!SmArrivalConfirmed(position)) return "等待小车确认；保留输入，确认后再提交。";
        if (cycle.AutoSuppressed && CurrentRound(position) is null && cycle.SubmittedOperation is null)
            return "等待可信取件边界；显示结束不证明包裹已取下。";
        if (cycle.SubmittedOperation is { } submitted && submitted != exceptOperation)
            return "本件已提交，请先取下包裹结束本件，再处理下一件。";
        if (debug && !PositionSupplyEnabled(position)) return "调试真实发送须先启用并确认本位小车；不能向已撤车的位置发送。";
        return null;
    }
    public async Task<StationHeartbeatIntent?> BeginHeartbeatAsync(long requestId, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            // Startup owns configuration/recovery writes before its workers are
            // published. Do not let the integration's immediate first tick race
            // those writes on the repository's single connection.
            if (!Volatile.Read(ref stationStartupCompleted) || fatalStorage.Task.IsCompleted || configurationSaving || stopping.IsCancellationRequested) return null;
            if (repository is null || stopped) throw new OperationCanceledException("Runtime stopped", token);
            if (ports?.Wcs is not { } port || !PortMaintenanceClear(port)) return null;
            var members = new List<StationHeartbeatMember>();
            foreach (var position in positions.Keys)
            {
                var included = UsesSmArrival(position) && HeartbeatIncludes(position);
                var cycle = SmCycle(position);
                var uncertain = cycle.UncertainMembership ?? (cycle.HeartbeatPending is not null || cycle.HeartbeatMaintenanceLease ? cycle.HeartbeatIncluded : (bool?)null);
                var cause = cycle.RecoveryCause;
                if (cycle.HeartbeatConfiguration is { } oldConfiguration && oldConfiguration != SmHeartbeatPositionConfiguration(position) && uncertain is not null)
                    cause |= SmRemoteRecoveryCause.MembershipMayApply;
                if (uncertain is { } old && old != included)
                    cause |= SmRemoteRecoveryCause.MembershipMayApply;
                var next = cycle with
                {
                    HeartbeatPending = requestId, HeartbeatIncluded = included, HeartbeatConfiguration = SmHeartbeatPositionConfiguration(position), UncertainMembership = uncertain, HeartbeatMaintenanceLease = false,
                    Withdrawn = cycle.Withdrawn || !included, RecoveryCause = cause
                };
                // The first durable intent covers subsequent identical membership
                // sends until a state change. A crash conservatively retains that
                // possible effect; no response freshness is recovered from disk.
                // Changed membership/configuration and uncertainty always commit.
                var durable = repository.Cycle(position);
                static SmPositionCycle MembershipFacts(SmPositionCycle value) => value with
                { HeartbeatPending = null, Presence = TrayPresence.Unknown, Epoch = null, Sequence = 0, Evidence = null };
                if (durable?.HeartbeatPending is not null && MembershipFacts(durable) == MembershipFacts(next))
                    sm.Cycles[position] = next;
                else StoreSmCycle(next, "HeartbeatIntentPrepared");
                if (included) members.Add(new(position, Effective.StationCode!, Effective.Wcs!.Parameters[position + "-bcr-code"], PositionControl(position).Revision));
            }
            var intent = new StationHeartbeatIntent(requestId, SmHeartbeatConfiguration, members.ToArray())
            { Controls = positions.Keys.ToDictionary(p => p, p => PositionControl(p).Revision) };
            sm.Heartbeat = new(intent, configuration!.Current.Revision, port, portEpochs.GetValueOrDefault(port.InstanceId));
            return intent;
        }
        finally { gate.Release(); }
    }
    public async Task CompleteHeartbeatAsync(StationHeartbeatIntent intent, StationHeartbeatConfirmation confirmation)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var pending = sm.Heartbeat;
            var configurationCurrent = intent.Configuration == SmHeartbeatConfiguration &&
                pending?.ConfigurationRevision == configuration?.Current.Revision;
            var ownerCurrent = pending is not null && ReferenceEquals(pending.Intent, intent) &&
                ReferenceEquals(pending.Port, ports?.Wcs) && pending.PortEpoch == portEpochs.GetValueOrDefault(pending.Port.InstanceId) &&
                !confirmation.ConnectionLifetime.IsCancellationRequested && !stopping.IsCancellationRequested && !stopped;
            var window = new SmInductionState.ArrivalWindow(confirmation.ReceivedAt, confirmation.ValidUntil,
                confirmation.ReceivedTimestamp, confirmation.ConnectionLifetime);
            WriteRuntimeLog("RCS心跳", "心跳实际响应", new
            {
                intent.RequestId, intent.Configuration, intent.Controls, intent.MaintenanceLease, Members = intent.Members,
                confirmation.AttemptStartedAt, confirmation.Target, confirmation.HttpResponded, confirmation.HttpStatus,
                confirmation.ProtocolConfirmed,
                ReceivedAt = confirmation.ResponseBody is null ? (DateTimeOffset?)null : confirmation.ReceivedAt,
                ValidUntil = confirmation.ProtocolConfirmed ? (DateTimeOffset?)confirmation.ValidUntil : null, confirmation.ElapsedMs,
                Request = DiagnosticFragment(confirmation.RequestBody, 32768), Response = DiagnosticFragment(confirmation.ResponseBody, 32768),
                confirmation.ResponseBytes, confirmation.ResponseComplete, confirmation.Failure, confirmation.Vehicles,
                ConfigurationCurrent = configurationCurrent, OwnerCurrent = ownerCurrent,
                FreshAtGate = window.IsFresh(HeartbeatTimeForVerification),
                Positions = positions.Keys.Select(p => new
                {
                    PositionId = p, CurrentControlRevision = PositionControl(p).Revision,
                    CurrentMember = UsesSmArrival(p) && HeartbeatIncludes(p),
                    SentMember = intent.Members.Any(m => m.PositionId == p),
                    ControlCurrent = intent.Controls.GetValueOrDefault(p, -1) == PositionControl(p).Revision
                }).ToArray()
            }, confirmation.ProtocolConfirmed ? "信息" : "警告");
            // A late completion cannot consume another owner's intent or revoke a newer confirmation.
            if (repository is null || !ReferenceEquals(pending?.Intent, intent) || confirmation.RequestId != intent.RequestId) return;
            sm.Heartbeat = null;
            foreach (var position in positions.Keys)
            {
                var member = intent.Members.SingleOrDefault(m => m.PositionId == position);
                var included = member is not null;
                var cycle = SmCycle(position);
                if (cycle.HeartbeatPending != intent.RequestId) continue;
                cycle = cycle with
                {
                    HeartbeatPending = null, RecoveryToken = confirmation.ProtocolConfirmed ? cycle.RecoveryToken : Wire.Id(),
                    UncertainMembership = confirmation.ProtocolConfirmed ? cycle.UncertainMembership : cycle.UncertainMembership ?? included
                };
                if (!confirmation.ProtocolConfirmed) StoreSmCycle(cycle, "HeartbeatUnconfirmed");
                else sm.Cycles[position] = cycle;
                var revision = PositionControl(position).Revision;
                var current = configurationCurrent && ownerCurrent && cycle.HeartbeatIncluded == included &&
                    included == (UsesSmArrival(position) && HeartbeatIncludes(position)) &&
                    intent.Controls.GetValueOrDefault(position, -1) == revision &&
                    (member is null || member.ControlRevision == revision && member.StationCode == Effective.StationCode &&
                        member.BcrCode == Effective.Wcs?.Parameters.GetValueOrDefault(position + "-bcr-code"));
                // Check each lane separately: the previous lane may have committed a round to SQLite.
                if (!confirmation.ProtocolConfirmed || !current || !window.IsFresh(HeartbeatTimeForVerification))
                {
                    RevokeArrival(position);
                    continue;
                }
                var wasConfirmed = SmArrivalConfirmed(position);
                sm.MembershipConfirmations[position] = (revision, included);
                if (member is null) { RevokeArrival(position); continue; }
                var vehicle = confirmation.Vehicles.SingleOrDefault(v => v.StationCode == member.StationCode && v.CameraCode == member.BcrCode);
                if (vehicle is null || vehicle.ReceivedAt != window.ReceivedAt || vehicle.ValidUntil != window.ValidUntil ||
                    !window.IsFresh(HeartbeatTimeForVerification))
                {
                    RevokeArrival(position);
                    continue;
                }
                if (!wasConfirmed && cycle.VehicleNo == vehicle.VehicleNo)
                    sm.ArrivalCaptures.TryRemove(positions[position].ReaderDeviceId, out _);
                sm.ArrivalConfirmations[position] = (vehicle.VehicleNo, window);
                if (definition.RequiresNewArrival(cycle, vehicle))
                {
                    var next = definition.NewArrival(ReleaseSmPlacementClaim(cycle), vehicle, intent.RequestId, Wire.Id(), Wire.Id());
                    if (CurrentRound(position) is { } round)
                        EndSmRound(round, "VehicleChanged", replacementCycle: next);
                    else
                    {
                        repository!.Commit(null, "VehicleArrived", Wire.Encode(new { Cycle = next, PreviousOperation = cycle.TargetOperation ?? cycle.SubmittedOperation, Proof = "Confirmed vehicle change ends the previous placement; original request outcome is independent" }), cycle: next);
                        sm.Cycles[position] = next;
                        WriteRuntimeLog("小车到位", "新车到位，上一件已结束", new { Position = position, Cycle = next, PreviousOperation = cycle.TargetOperation ?? cycle.SubmittedOperation });
                    }
                    sm.ArrivalVisualBaselines.Remove(position);
                    sm.PresenceTimes.Remove(position); sm.PresenceCaptureTicks.Remove(position); blockedInputs.TryRemove(position, out _); blockedInputPictures.Remove(position);
                    sm.ArrivalCaptures.TryRemove(positions[position].ReaderDeviceId, out _);
                    InvalidatePresentation();
                }
            }
            MaintainSmArrivalCaptures();
        }
        catch (Exception error) when (IsStorageError(error)) { StorageFailed(error, "HeartbeatJournal"); throw; }
        finally { gate.Release(); }
    }
    void MaintainSmArrivalCaptures()
    {
        if (!definition.UsesArrivalRounds || stopping.IsCancellationRequested) return;
        foreach (var position in positions.Keys.Where(UsesSmArrival))
        {
            var reader = readers[positions[position].ReaderDeviceId];
            var active = SmCycle(position);
            var generation = active.Generation;
            var placement = active.PlacementGeneration ?? generation;
            if (!SmArrivalConfirmed(position) || active.RecoveryReason is not null) continue;
            var window = sm.ArrivalConfirmations[position].Window;
            var epoch = reader.Epoch;
            var sameBoundary = sm.ArrivalCaptures.TryGetValue(reader.Source.DeviceId, out var current) &&
                current.Generation == generation && current.PlacementGeneration == placement && current.Epoch == epoch;
            if (sameBoundary && current is not null)
            {
                if (current.Window != window) sm.ArrivalCaptures[reader.Source.DeviceId] = current with { Window = window };
                if (current.Ready || current.Failure is null || current.MinimumCaptureTicks > 0 && System.Diagnostics.Stopwatch.GetElapsedTime(current.MinimumCaptureTicks) < TimeSpan.FromSeconds(1)) continue;
            }
            if (reader.Health?.IsValid(DateTimeOffset.UtcNow) != true || reader.Source is not IProductionArrivalSource source ||
                !sm.ArrivalBoundaryWorkers.Add(reader.Source.DeviceId)) continue;
            var boundaryTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            // Reapply only the same local cache-cutover identity, never an RCS request.
            var boundary = new ProductionArrivalCapture(generation, sameBoundary ? current!.BoundaryId : Wire.Id());
            sm.ArrivalCaptures[reader.Source.DeviceId] = new(generation, placement, epoch, boundary.BoundaryId, boundaryTicks, false, window);
            auxiliary.Add(Task.Run(async () =>
            {
                Exception? failure = null;
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                try { await DeviceCallAsync(reader.Source.DeviceId, () => source.SetArrivalAsync(boundary, stopping.Token), stopping.Token).ConfigureAwait(false); }
                catch (Exception error) { failure = error; }
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    var cycle = SmCycle(position);
                    if (cycle.Generation == generation && (cycle.PlacementGeneration ?? cycle.Generation) == placement &&
                        reader.Epoch == epoch && ReferenceEquals(readers[reader.Source.DeviceId], reader) &&
                        SmArrivalConfirmed(position) && cycle.RecoveryReason is null &&
                        sm.ArrivalCaptures.TryGetValue(reader.Source.DeviceId, out var pending) && pending.BoundaryId == boundary.BoundaryId)
                    {
                        sm.ArrivalCaptures[reader.Source.DeviceId] = pending with
                        { Ready = failure is null, Window = sm.ArrivalConfirmations[position].Window, Failure = failure?.Message };
                        sm.PresenceTimes.Remove(position); sm.PresenceCaptureTicks.Remove(position); sm.ContinuousPresence.Remove(position);
                        StoreSmCycle(cycle with { Presence = TrayPresence.Unknown, Epoch = epoch, Sequence = 0, Evidence = null },
                            failure is null ? "ArrivalCaptureReady" : "ArrivalCaptureFailed");
                    }
                    WriteRuntimeLog("小车到位", failure is null ? "相机到位边界完成" : "相机到位边界未确认", new
                    { Position = position, Generation = generation, Epoch = epoch, ElapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, Error = failure?.ToString() }, failure is null ? "信息" : "警告");
                }
                finally { sm.ArrivalBoundaryWorkers.Remove(reader.Source.DeviceId); gate.Release(); }
            }));
        }
    }
    // Callback prefilter: one immutable publication, never the gate-owned cycles.
    bool CameraArrivalPublished(Observation observation) => !sm.RequiresArrivalCapture ||
        sm.ArrivalCaptures.TryGetValue(observation.DeviceId, out var capture) && capture.Accepts(observation, HeartbeatTimeForVerification);

    // Consumer and T1 run under gate and must still compare the original physical identities.
    bool SmCameraArrivalCurrent(string position, Observation observation)
    {
        if (!UsesSmArrival(position)) return true;
        var cycle = SmCycle(position);
        return PositionSupplyEnabled(position) && sm.ArrivalCaptures.TryGetValue(observation.DeviceId, out var capture) &&
            positions[position].ReaderDeviceId == observation.DeviceId && capture.Epoch == readers[observation.DeviceId].Epoch &&
            capture.Generation == cycle.Generation && capture.PlacementGeneration == (cycle.PlacementGeneration ?? cycle.Generation) &&
            capture.Accepts(observation, HeartbeatTimeForVerification);
    }
    // A missed heartbeat alone need not interrupt an unchanged, running lane.
    // Surface its custody when it prevents activation or enabling that lane.
    SmMembershipReview? MembershipReview(SmPositionCycle cycle)
    {
        if (cycle.TargetOperation is not null || cycle.UncertainMembership is null && cycle.RecoveryReason is null) return null;
        var blocks = configuration?.Current.Pending is { } candidate && BlocksMembershipChange(cycle, candidate);
        if (!blocks && cycle.RecoveryReason is null && PositionSupplyEnabled(cycle.PositionId)) return null;
        return new(cycle.UncertainMembership, blocks, RemoteReviewReady(cycle.PositionId));
    }
    bool RemoteReviewReady(string position) =>
        PositionControl(position).Mode == StationPositionMode.Disabled && SmMembershipConfirmed(position, false) &&
        !PositionDrainRequired(position) && SmCycle(position).HeartbeatPending is null &&
        !sm.ArrivalBoundaryWorkers.Contains(positions[position].ReaderDeviceId);

    SmArrivalSnapshot? SmArrivalProjection(string position)
    {
        if (!definition.UsesArrivalRounds) return null;
        var cycle = SmCycle(position);
        sm.ArrivalCaptures.TryGetValue(positions[position].ReaderDeviceId, out var capture);
        return new(cycle.VehicleNo, cycle.Generation, !UsesSmArrival(position) || SmArrivalConfirmed(position), cycle.SubmittedOperation is not null,
            SmArrivalConfirmed(position) && capture is { Ready: true } && capture.Generation == cycle.Generation &&
            capture.PlacementGeneration == (cycle.PlacementGeneration ?? cycle.Generation) &&
            capture.Epoch == readers[positions[position].ReaderDeviceId].Epoch && capture.Window.IsFresh(HeartbeatTimeForVerification),
            cycle.RecoveryReason ?? (CurrentRound(position) is null && cycle.TargetOperation is not null ?
                "本件已结束，RCS 尚未确认格口绑定。请停用本位并联系维护确认该请求已绑定或已取消，再处理下一件。" : null), cycle.TargetOperation)
        { MembershipReview = MembershipReview(cycle), Configured = PositionHasRcsCode(position), CaptureFailure = capture?.Failure is not null ? "相机换车边界未确认；可核对后人工提交，或联系维护检查相机。" : null,
            SubmissionAttempted = cycle.SubmissionAttempted, PlacementBoundary = cycle.PlacementGeneration ?? cycle.Generation, RecoveryToken = ReviewToken(cycle), PlacementClosed = UsesSmArrival(position) && cycle.AutoSuppressed && cycle.SubmittedOperation is null && CurrentRound(position) is null };
    }
    SmPositionCycle[] SmCyclesAfterOperation(ParcelOperation op, bool firstAttempt)
    {
        if (op.PositionId is not { } position || !UsesSmArrival(position)) return [];
        return definition.ProjectDestinationCustody(SmCycle(position), op, firstAttempt);
    }
    bool SmTargetDispatchAllowed(ParcelOperation op) => !definition.UsesArrivalRounds ||
        SmTargetBlock(op.PositionId!, op.Id, IsDebugRequest(op)) is null &&
        (!UsesSmArrival(op.PositionId!) || op.ArrivalGeneration == SmCycle(op.PositionId!).Generation);
    public async Task<BusinessReceipt> ConfirmRemoteRecoveryAsync(ConfirmSmRemoteRecovery request, CancellationToken token)
    {
        var authority = Management.Require();
        if (!Guid.TryParseExact(request.CommandId, "N", out _) || request.PositionId is not ("left" or "right") ||
            string.IsNullOrWhiteSpace(request.ExternalEvidence) || request.ExternalEvidence.Length > 2048 || request.ExternalEvidence.Any(char.IsControl))
            throw new ArgumentException("请填写客户RCS原请求已绑定或取消、旧心跳成员变更已收口及本位停用状态的外部核对依据。");
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            authority.ThrowIfCancellationRequested(); Management.Require();
            var command = new BusinessCommand(request.CommandId, 0, "ConfirmRemoteRecovery", request.PositionId, Wire.Encode(request));
            if (repository!.PriorCommand(command) is { } prior) return prior;
            var cycle = SmCycle(request.PositionId);
            string[] related = [request.PositionId];
            if (configurationSaving || stopping.IsCancellationRequested || request.RuntimeId != runtimeId ||
                cycle.Generation != request.ExpectedGeneration || cycle.TargetOperation != request.ExpectedTargetOperation ||
                ReviewToken(cycle) != request.ExpectedRecoveryToken || PositionControl(request.PositionId).Revision != request.ExpectedControlRevision ||
                cycle.TargetOperation is null && MembershipReview(cycle) is null || !RemoteReviewReady(request.PositionId))
                return new("Rejected", "先停用本位并等实际成员移除确认、调用及回执收口，再核对客户RCS。", repository.Revision);
            var original = ReviewOriginal(cycle);
            ParcelOperation? owner = null;
            if (original is not null && (original.PositionId != request.PositionId ||
                !operations.TryGetValue(original.OperationId, out owner) ||
                repository.ReadOperation(owner.Id) is not { } stored ||
                repository.MissingSubmit(original.OccurrenceId, stored) != original ||
                sm.Executions.Contains(owner.Id) || StageRunning(owner)))
                return new("Rejected", "原请求或回执责任已变化，请重新核对。", repository.Revision);
            var next = related.Select(p => SmCycle(p) with { RecoveryCause = SmRemoteRecoveryCause.None, TargetOperation = null, UncertainMembership = null, RecoveryToken = Wire.Id() }).ToArray();
            var receipt = new BusinessReceipt("Accepted", "已记录原请求及心跳成员核对；启用并等待本位小车确认后可继续。", repository.Revision + 1);
            var actor = ManagementEvidence ?? throw new UnauthorizedAccessException();
            authority.ThrowIfCancellationRequested();
            repository.Commit(owner, "RemoteTargetRecoveryConfirmed", Wire.Encode(new { request, Actor = actor, MissingOriginal = original }), command: command, commandResult: receipt, cycles: next);
            foreach (var confirmed in next) sm.Cycles[confirmed.PositionId] = confirmed;
            return receipt;
        }
        catch (Exception error) when (IsStorageError(error)) { StorageFailed(error, "RemoteTargetRecovery"); throw; }
        finally { gate.Release(); }
    }
}
