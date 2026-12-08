using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime : ICameraInspection
{
    readonly CameraInspectionState cameraInspection = new();
    void InitializeCameraInspection()
    {
        if (!definition.SupportsInspectionCapture) return;
        try { cameraInspection.Store = new(directory!, () => Effective.Retention?.MinimumFreeBytes ?? SystemParameterDefaults.MinimumFreeBytes); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { cameraInspection.StoreFailure = "无法读取相机诊断数据，请导出诊断记录。"; }
    }
    public Task<CameraInspectionStatus> CameraInspectionStatusAsync(CancellationToken token) => InspectionRead(t => Task.Run(() =>
    {
        var current = Volatile.Read(ref cameraInspection.Collecting);
        var session = current?.Id ?? cameraInspection.LastSession;
        if (cameraInspection.Store is { } store)
        {
            var value = store.Status(session, false) with { SingleReadRounds = cameraInspection.SingleRead };
            if (cameraInspection.StoreFailure is { } failed) return value with { State = "Faulted", Detail = failed };
            if (current is null && value.State is "Active" or "Preparing")
                return value with { State = cameraInspection.Control.CurrentCount == 0 ? "Transitioning" : "Stopped", Detail = "当前没有活动调试采集，正常供包不受影响。" };
            return value;
        }
        return new CameraInspectionStatus(session, null, "Unavailable", false, null, 0, 0, 0, 0,
            cameraInspection.StoreFailure ?? "诊断集合尚未打开。", "")
        { SingleReadRounds = cameraInspection.SingleRead };
    }, t), token);
    static void ValidateInspectionCommand(string id, string reason)
    {
        if (!Guid.TryParseExact(id, "N", out _) || string.IsNullOrWhiteSpace(reason) || reason.Length is < 5 or > 1024)
            throw new InvalidOperationException("调试命令身份或说明无效，请重新操作。");
    }
    IObservationInspectionSource[] InspectionSources(string? deviceId = null) => readers.Values.Where(r =>
        (deviceId is null || r.Source.DeviceId == deviceId) && !ParcelConnectionSetup.IsDeferred(Effective, r.Source.DeviceId)).Select(r => r.Source)
        .Select(source => source as IObservationInspectionSource ?? throw new InvalidOperationException("当前相机来源不支持原帧关联：" + source.DeviceId)).ToArray();
    public Task<CameraInspectionStatus> BeginCameraInspectionAsync(BeginCameraInspection command, CancellationToken token) => OwnedAdministration(async owned =>
    {
        using var requested = CancellationTokenSource.CreateLinkedTokenSource(owned, token); var t = requested.Token;
        ValidateInspectionCommand(command.CommandId, command.Reason);
        if (command.Mode != CameraInspectionMode.ObserveProduction)
            throw new InvalidOperationException("调试隔离已删除；请使用当前扫码调试页面，正常供包继续运行。");
        if (command.SingleReadRounds && command.DeviceId is not null)
            throw new InvalidOperationException("单次扫码在触发时选择相机；固定采样相机仅用于连续试扫。");
        if (command.Limits.DurationMinutes is < 1 or > 60 || command.Limits.ImageMiB is < 64 or > 2048 || command.Limits.Records is < 1000 or > 500000)
            throw new InvalidOperationException("调试预算：1～60分钟、64～2048MiB原图、1000～500000条元数据。");
        var authority = Management.Require(); var actor = ManagementEvidence ?? throw new UnauthorizedAccessException();
        await cameraInspection.Control.WaitAsync(t).ConfigureAwait(false);
        string? id = null; IObservationInspectionSource[] sources = [];
        try
        {
            await gate.WaitAsync(t).ConfigureAwait(false);
            try
            {
                authority.ThrowIfCancellationRequested(); Management.Require();
                if (!definition.SupportsInspectionCapture || command.RuntimeId != runtimeId || stopped || stopping.IsCancellationRequested || repository is null || configuration is null)
                    throw new InvalidOperationException("运行实例已变化，请重新读取调试状态。");
                if (InspectionStore.FindCommand(command.CommandId, Wire.Hash(Wire.Encode(command))) is { } existing) return InspectionStore.Status(existing, false);
                if (cameraInspection.Collecting is not null) throw new InvalidOperationException("已有调试采集正在运行，请先结束该采集。");
                if (configuration.Current.Pending is not null) throw new InvalidOperationException("存在待重启配置；请先应用并核对生效参数，再开始扫码调试。");
                if (command.ExpectedConfigurationRevision != configuration.Current.Revision || configurationSaving || maintenanceOperations.Count != 0)
                    throw new InvalidOperationException("生效配置修订或维护状态已变化，请重新核对后操作。");
                sources = InspectionSources(command.DeviceId);
                if (sources.Length == 0) throw new InvalidOperationException("所选相机未配置或已变化，请重新选择后采样。");
                if (InspectionStore.Fault is { } previousFault)
                {
                    var previousError = InspectionStore.LastFailure?.ToString();
                    await InspectionStore.RetryAfterFailureAsync(t).ConfigureAwait(false);
                    Diagnostic("相机调试", "重新尝试诊断采集", detail: Wire.Encode(new { PreviousFault = previousFault, PreviousError = previousError, Dropped = InspectionStore.Dropped }));
                }
                id = Wire.Id(); var expires = new[] { DateTimeOffset.UtcNow.AddMinutes(command.Limits.DurationMinutes), actor.ExpiresAt }.Min();
                InspectionStore.Begin(id, command, actor, expires, Wire.Hash(Wire.Encode(Effective)));
                // A single-read session can expire before it ever reaches Arm.
                // Its cleanup still belongs to this management window.
                if (ManagementWorkspaceOpen) workspaceInspectionSessions.TryAdd(id, 0);
                cameraInspection.LastSession = id;
                Volatile.Write(ref cameraInspection.Collecting, new(id, command.Mode, expires, authority,
                    System.Diagnostics.Stopwatch.GetTimestamp(), expires - DateTimeOffset.UtcNow, sources));
                cameraInspection.SingleRead = command.SingleReadRounds;
            }
            finally { gate.Release(); }
            // Read rounds attach their passive observer to the selected camera when armed.
            // A continuous sample observes normal frames; neither path changes business admission.
            if (!command.SingleReadRounds)
            {
                var registration = new InspectionRegistration(id!, false, frame =>
                {
                    var current = Volatile.Read(ref cameraInspection.Collecting);
                    return current?.Id == id && !current.Authority.IsCancellationRequested && current.Expires > DateTimeOffset.UtcNow &&
                        System.Diagnostics.Stopwatch.GetElapsedTime(current.StartedTicks) < current.Lifetime && InspectionStore.Offer(id!, frame);
                });
                foreach (var source in sources) await ApplyInspectionAsync(source, registration, t).ConfigureAwait(false);
            }
            authority.ThrowIfCancellationRequested(); Management.Require();
            InspectionStore.State(id!, "Active", "调试采集已开始；正常供包继续，调试请求仅在明确发送时调用实际RCS服务。");
            Diagnostic("相机调试", "调试采集已开始", detail: Wire.Encode(new { Session = id, command.Reason, command.DeviceId, Actor = actor }));
            return InspectionStore.Status(id, false) with { SingleReadRounds = cameraInspection.SingleRead };
        }
        catch (Exception error)
        {
            // Validation failures must not retire a collection owned by another command.
            if (id is not null)
            {
                if (cameraInspection.Collecting?.Id == id) Volatile.Write(ref cameraInspection.Collecting, null);
                foreach (var source in sources)
                    try { await ApplyInspectionAsync(source, null, CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception cleanup) { Diagnostic("相机调试", "采集清理未完成", "警告", cleanup.ToString()); }
            }
            if (id is not null && cameraInspection.Store is { } store)
                try { store.State(id, "Faulted", "调试采集未能开始；正常供包状态未改变。", close: true); }
                catch (Exception report) { cameraInspection.StoreFailure = "调试启动回执未保存；请导出诊断记录。"; Diagnostic("相机调试", "启动回执未保存", "警告", report.ToString()); }
            Diagnostic("相机调试", "调试采集启动失败", "警告", error.ToString());
            throw;
        }
        finally { cameraInspection.Control.Release(); }
    });
    public Task<CameraInspectionStatus> EndCameraInspectionAsync(EndCameraInspection command, CancellationToken token) => OwnedAdministration(async owned =>
    {
        using var requested = CancellationTokenSource.CreateLinkedTokenSource(owned, token); var t = requested.Token;
        ValidateInspectionCommand(command.CommandId, command.Reason); var authority = Management.Require();
        await cameraInspection.Control.WaitAsync(t).ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref cameraInspection.Collecting);
            if (current?.Id != command.SessionId)
            {
                if (cameraInspection.LastSession == command.SessionId && cameraInspection.Store is { } endedStore) return endedStore.Status(command.SessionId, false);
                throw new InvalidOperationException("不是当前调试采集，不能结束其他会话。");
            }
            if (command.CloseReadRounds && (!cameraInspection.SingleRead || readRound?.Id != command.ExpectedRoundId))
                throw new CameraReadRoundConflictException("扫码轮次已变化；本窗口不结束其他窗口的当前轮次。");
            await EndReadRoundAsync(t, command.SessionId).ConfigureAwait(false);
            t.ThrowIfCancellationRequested(); authority.ThrowIfCancellationRequested(); Management.Require();
            List<Exception> errors = []; var detached = true;
            foreach (var source in current.Sources)
                try { await ApplyInspectionAsync(source, null, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error) { errors.Add(error); detached = false; }
            try { if (cameraInspection.Store is { } store) await store.FlushAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error) { errors.Add(error); }
            Volatile.Write(ref cameraInspection.Collecting, detached ? null : current with { Expires = DateTimeOffset.MinValue });
            try { InspectionStore.State(command.SessionId, errors.Count == 0 ? "Closed" : "Faulted", errors.Count == 0
                ? "调试采集已结束；正常供包与原请求责任保持。" : "调试停止未完整结束，原资源保留并继续清理；请查看诊断记录。", close: detached); }
            catch (Exception error) { errors.Add(error); }
            if (errors.Count != 0) throw new AggregateException("调试采集停止未完整结束。", errors);
            Diagnostic("相机调试", "调试采集已结束", detail: Wire.Encode(new { Session = command.SessionId, Command = command, Actor = ManagementEvidence }));
            return InspectionStore.Status(command.SessionId, false);
        }
        finally { cameraInspection.Control.Release(); }
    });
    public async Task<CameraInspectionStatus> StopCameraInspectionCaptureAsync(string sessionId, string reason, CancellationToken token)
        => await EndCameraInspectionAsync(new(Wire.Id(), sessionId, false, false, reason), token).ConfigureAwait(false);
    void CheckCameraInspectionLease()
    {
        if (cameraInspection.Store is { } originalStore && Volatile.Read(ref cameraInspection.Collecting) is null && DateTimeOffset.UtcNow >= cameraInspection.NextRetention && cameraInspection.Retention is not { IsCompleted: false })
        {
            cameraInspection.NextRetention = DateTimeOffset.UtcNow.AddMinutes(1); var days = Effective.Retention?.DiagnosticLogDays ?? 7;
            cameraInspection.Retention = Task.Run(async () =>
            {
                try
                {
                    await cameraInspection.Control.WaitAsync(stopping.Token).ConfigureAwait(false);
                    try { if (cameraInspection.Collecting is null) { await originalStore.FlushAsync(stopping.Token).ConfigureAwait(false); originalStore.PruneClosed(days, null); } }
                    finally { cameraInspection.Control.Release(); }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                catch (Exception error) { cameraInspection.StoreFailure = "诊断文件清理失败，请检查目录权限和磁盘空间。"; Diagnostic("相机调试", "诊断清理未完成", "警告", error.ToString()); }
            });
            auxiliary.Add(cameraInspection.Retention);
        }
        var current = Volatile.Read(ref cameraInspection.Collecting); if (current is null) return;
        var expired = current.Authority.IsCancellationRequested || current.Expires <= DateTimeOffset.UtcNow || System.Diagnostics.Stopwatch.GetElapsedTime(current.StartedTicks) >= current.Lifetime;
        if (!expired && cameraInspection.Store?.Fault is null) return;
        if (!cameraInspection.TryQueueExpiry()) return;
        if (readRound?.Session == current.Id) readRound.Cancel.Cancel();
        auxiliary.Add(Task.Run(async () =>
        {
            await cameraInspection.Control.WaitAsync().ConfigureAwait(false);
            try
            {
                // Closing the original management window already restores its
                // sources under cameraInspection.Control. A queued expiry cleanup for
                // that closed session must not clear the live SDK buffers again.
                if (ReferenceEquals(cameraInspection.Collecting, current) && (!workspaceInspectionSessions.ContainsKey(current.Id) || ManagementWorkspaceOpen))
                    foreach (var source in current.Sources) await ApplyInspectionAsync(source, null, CancellationToken.None).ConfigureAwait(false);
                if (ReferenceEquals(cameraInspection.Collecting, current)) Volatile.Write(ref cameraInspection.Collecting, null);
                cameraInspection.Store?.State(current.Id, expired ? "Expired" : "Faulted", "调试采集已停止；原请求保留，正常供包状态未改变。", close: true);
            }
            catch (Exception error) { cameraInspection.StoreFailure = "调试停止回执未保存，请导出诊断记录。"; Diagnostic("相机调试", "调试停止未完成", "警告", error.ToString()); }
            finally { cameraInspection.Control.Release(); cameraInspection.CompleteExpiry(); }
        }));
    }
}
