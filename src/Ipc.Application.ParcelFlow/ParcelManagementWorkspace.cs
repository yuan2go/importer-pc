using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime : IManagementWorkspace
{
    string? managementWorkspace;
    readonly System.Collections.Concurrent.ConcurrentDictionary<IObservationInspectionSource, byte> workspaceSources = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> workspaceInspectionSessions = new(StringComparer.Ordinal);
    bool ManagementWorkspaceOpen => Volatile.Read(ref managementWorkspace) is not null;
    public Task<string?> ReadManagementWorkspaceOwnerAsync(CancellationToken token) =>
        OwnedRead(_ => Task.FromResult(Volatile.Read(ref managementWorkspace)), token);
    InspectionRegistration? WorkspaceRegistration(InspectionRegistration? registration)
    {
        var window = Volatile.Read(ref managementWorkspace);
        if (window is null) return AutomaticReadRegistration(registration);
        workspaceInspectionSessions.TryAdd(registration?.Id ?? window, 0);
        return registration is null
            ? new(window, true, _ => true, false) { DecodeAllowed = _ => false }
            : registration with { Isolated = true, DecodeAllowed = registration.CaptureAllowed ?? (_ => registration.CaptureImages) };
    }
    async Task ApplyInspectionAsync(IObservationInspectionSource source, InspectionRegistration? registration, CancellationToken token)
    {
        if (ManagementWorkspaceOpen) workspaceSources.TryAdd(source, 0);
        await source.SetInspectionAsync(WorkspaceRegistration(registration), token).ConfigureAwait(false);
        if (!ManagementWorkspaceOpen) workspaceSources.TryRemove(source, out _);
    }

    public Task<BusinessReceipt> SetManagementWorkspaceAsync(string windowId, bool open, CancellationToken token) => OwnedAdministration(async owned =>
    {
        if (!Guid.TryParseExact(windowId, "N", out _)) throw new ArgumentException("管理窗口身份无效。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, owned);
        WriteRuntimeLog("管理中心", "管理窗口切换开始", new { WindowId = windowId, Open = open });
        await cameraInspection.Control.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            string? closingSession = null;
            await gate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (!definition.SupportsManagedWorkspace || stopped) throw new InvalidOperationException("供包台尚未就绪。");
                if (open) Management.Require();
                if (managementWorkspace is { } current && current != windowId) throw new InvalidOperationException("另一个管理窗口尚未关闭。");
                if (open && managementWorkspace == windowId) return new BusinessReceipt("Opened", "原管理窗口已打开。", repository?.Revision ?? 0);
                if (open && cameraInspection.Collecting is not null) throw new InvalidOperationException("请先结束原调试采集，再打开管理窗口。");
                if (!open && managementWorkspace is null) return new BusinessReceipt("Restored", "管理窗口已关闭。", repository?.Revision ?? 0);
                // Close needs the original window identity, not a still-valid
                // password lease; expiry must never strand a production fence.
                if (open) Volatile.Write(ref managementWorkspace, windowId);
                else closingSession = cameraInspection.Collecting?.Id ?? readRound?.Session ?? "";
                InvalidatePresentation();
            }
            finally { gate.Release(); }
            if (!open)
            {
                // The existing round closer cancels first and drains its worker
                // outside gate. Closing an unsent scan must not wait for a code
                // or the thirty-second scan deadline; sent requests retain their guards.
                await EndReadRoundAsync(linked.Token, closingSession!).ConfigureAwait(false);
                await gate.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    if (cameraInspection.Collecting is { } collection)
                        cameraInspection.Store?.State(collection.Id, "Stopped", "管理中心已关闭。", close: true);
                    Volatile.Write(ref cameraInspection.Collecting, null);
                }
                finally { gate.Release(); }
            }
            // A disconnected or unconfigured camera has no capture loop to pause.
            // It must not prevent entry to the window needed to repair its settings.
            var readPauseConfirmed = true;
            foreach (var reader in readers.Values.Where(r => r.Health?.Health == DeviceHealth.Ready))
                if (reader.Source is IObservationInspectionSource source)
                {
                    if (open)
                    {
                        try { await ApplyInspectionAsync(source, null, linked.Token).ConfigureAwait(false); }
                        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException or NotSupportedException)
                        {
                            // Admission is already fenced. Keep this window available
                            // to diagnose the failed SDK boundary; do not resume or
                            // discard the original undelivered input to enter settings.
                            readPauseConfirmed = false;
                            Diagnostic("管理中心", "供包已暂停，相机读码切换待确认", "错误", reader.Source.DeviceId + ": " + error);
                        }
                    }
                    else if (workspaceSources.ContainsKey(source))
                    {
                        await source.SetInspectionAsync(AutomaticReadRegistration(null), linked.Token).ConfigureAwait(false);
                        workspaceSources.TryRemove(source, out _);
                    }
                }
            if (!open)
            {
                await gate.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    foreach (var reader in readers.Values)
                        if (ReaderSupplyActive(reader.Source.DeviceId) && reader.Source is ITrayPresenceSource tray)
                            tray.CancelEmptyTrayCalibration();
                    Volatile.Write(ref managementWorkspace, null);
                    foreach (var source in workspaceSources.Keys.Where(source => !readers.Values.Any(r => ReferenceEquals(r.Source, source))))
                        workspaceSources.TryRemove(source, out _);
                    InvalidatePresentation();
                }
                finally { gate.Release(); }
            }
            await gate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                WriteRuntimeLog("管理中心", open ? "自动供包及读码已暂停" : "已恢复管理前的供包状态",
                    new { WindowId = windowId, Open = open, SoftwarePaused = repository?.Paused, ReadPauseConfirmed = readPauseConfirmed });
                WriteStationState(open ? "ManagementOpened" : "ManagementClosed", force: true);
            }
            finally { gate.Release(); }
            return new BusinessReceipt(open ? readPauseConfirmed ? "Paused" : "PausedWithCameraWarning" : "Restored",
                open ? readPauseConfirmed ? "自动供包及读码已暂停。" : "供包已暂停，部分相机的读码切换尚未确认；请在运维工具的设备调试中查看。" : "已恢复管理前的供包状态。", repository?.Revision ?? 0);
        }
        catch (Exception error)
        {
            WriteRuntimeLog("管理中心", "管理窗口切换未完成", new { WindowId = windowId, Open = open, Error = error.ToString() }, "错误");
            throw;
        }
        finally { cameraInspection.Control.Release(); }
    });
}
