using System.Windows;
using Ipc.Presentation.Wpf;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

// Read-only wording and navigation hints. Application remains the command authority.
public sealed partial class SupplyStationViewModel
{
    public string[] MissingConnections
    {
        get
        {
            if (Snapshot is not { } s) return [];
            var missing = new List<string>(); var c = s.Configuration.Effective;
            if (c.Wcs is null || ParcelConnectionSetup.IsDeferred(c, c.Wcs.InstanceId)) missing.Add("RCS");
            return missing.ToArray();
        }
    }
    public bool ShowSetupGuidance => Fresh && MissingConnections.Length > 0 &&
        !Left.HasCurrentInput && !Right.HasCurrentInput && Snapshot?.Positions?.Any(p => p.Admit) != true &&
        Snapshot?.Operations.Any(o => o.Wcs?.State is StageState.Unknown or StageState.Conflict) != true;
    public string SetupHeading => UiText.Format("Header.Connections", MissingConnections.Length);
    public string SetupItems => string.Join("、", MissingConnections);
    public string SetupInstruction => UiText.Get("Header.ConfigureRcsFirst");
    public enum StationStatusTone { Ready, Warning, Blocked }
    (StationStatusTone Tone, string Title, string Notice) operatorHeader =
        (StationStatusTone.Blocked, UiText.Get("Header.StatusInterrupted"), OperatorCopy.StaleStep);
    public StationStatusTone OperatorStatusTone => operatorHeader.Tone;
    public string OperatorStatus => UiText.Authored(operatorHeader.Title);
    public Visibility StationAlertVisibility => !Fresh || Snapshot is null || Snapshot.Paused || IsDeviceDebugPaused
        ? Visibility.Visible : Visibility.Collapsed;
    bool IsDeviceDebugPaused => Snapshot?.Positions?.Any(position => position.BlockingReasons.Any(reason =>
        reason.StartsWith("运维设备调试已进入，", StringComparison.Ordinal))) == true;
    public string OperatorNotice => UiText.Authored(operatorHeader.Notice);

    (StationStatusTone, string, string) DescribeOperatorHeader()
    {
        if (!Fresh || Snapshot is not { } snapshot)
            return (StationStatusTone.Blocked, UiText.Get("Header.StatusInterrupted"), OperatorCopy.StaleStep);
        if (snapshot.Paused)
            return (StationStatusTone.Blocked, "供包已暂停", CanResumeInViewport
                ? UiText.Get("Header.ResumeInstruction")
                : Left.PauseReason + " · " + Left.PauseInstruction);
        if (IsDeviceDebugPaused)
            return (StationStatusTone.Blocked, "供包已暂停", UiText.Get("Header.DebugActive"));
        if (RcsState == RcsConnectionState.Offline)
            return (StationStatusTone.Blocked, UiText.Get("Header.Hold"), UiText.Get(RcsEndpointInUse ? "Work.RcsInUse" : "Header.RcsOffline"));
        if ((!Left.SupplyEnabled || !Left.SupplyConfigured) && (!Right.SupplyEnabled || !Right.SupplyConfigured))
            return (StationStatusTone.Blocked, "", "");
        if (RcsState == RcsConnectionState.Deferred)
            return (StationStatusTone.Blocked, UiText.Get("Header.Hold"), UiText.Get("Header.ConfigureRcs"));
        if (RcsState is RcsConnectionState.Unknown or RcsConnectionState.AwaitingConfirmation)
            return (StationStatusTone.Blocked, UiText.Get("Header.Hold"), UiText.Get("Header.AwaitRcs"));
        if (snapshot.State == "Stopped")
            return (StationStatusTone.Blocked, UiText.Get("Header.Hold"), UiText.Get("Header.Stopping"));

        var left = PositionWorking(Left, snapshot);
        var right = PositionWorking(Right, snapshot);
        if (left && right)
        {
            var waitingForRemoval = snapshot.Positions?.Any(p => p.Admit || p.BarcodeInput?.Manual == true) != true;
            return (StationStatusTone.Ready, waitingForRemoval ? "等待取件" : UiText.Get("Header.Ready"), "");
        }
        if (left) return (StationStatusTone.Warning, UiText.Get("Header.RightUnavailable"), UiText.Get("Header.LeftContinues"));
        if (right) return (StationStatusTone.Warning, UiText.Get("Header.LeftUnavailable"), UiText.Get("Header.RightContinues"));
        return (StationStatusTone.Blocked, UiText.Get("Header.Hold"), UiText.Get("Header.CheckLanes"));
    }

    static bool PositionWorking(SupplyStationPositionViewModel view, ParcelSnapshot snapshot)
    {
        var position = snapshot.Positions?.SingleOrDefault(p => p.Id == view.PositionId);
        if (position is null || !view.SupplyEnabled || !view.SupplyConfigured ||
            view.HasUncertainOriginal || position.Arrival?.RecoveryReason is not null) return false;
        if (position.Admit || position.BarcodeInput?.Manual == true) return true;
        // The placement may still be waiting for removal after its success display expires.
        // Ignore the placement's normal hold only when there is no independent blocker.
        var waitingForRemoval = view.SlotAvailable || view.CenteredRcsRejection ||
            position is { PlacementStillOccupied: true, ResultDisplayExpired: true, AutomaticSuppressed: true } ||
            position is { CurrentRoundId: null, AutomaticSuppressed: true,
                Arrival: { Confirmed: true, Submitted: true, SubmissionAttempted: true } };
        return waitingForRemoval && position.Arrival?.TargetOperation is null &&
            position.BlockingReasons.All(reason => reason is
                "本件已提交，请先取下包裹结束本件，再处理下一件。" or
                "本轮已提交，请先结束本轮，不得重复取格口。");
    }
    bool HasConfiguredWorkConnection => Snapshot is { } s &&
        (ParcelBindings.Readers(s.Configuration.Effective).Any(r => !ParcelConnectionSetup.IsDeferred(s.Configuration.Effective, r.DeviceId)) ||
         s.Configuration.Effective.Wcs is { } w && !ParcelConnectionSetup.IsDeferred(s.Configuration.Effective, w.InstanceId));
    public string ReconnectHint => !IsManagementMode ? "请先进入管理模式。" : !Fresh ? "等待状态读取恢复后再重连。" :
        !HasConfiguredWorkConnection ? "尚无已配置的相机或 RCS；请先完成配置、保存并重启。" :
        Busy ? "正在处理其他操作，请稍候。" :
        Snapshot?.Operations.Any(o => o.State == ParcelState.ResolvingWcs) == true ? "仍有任务等待回应，请稍后重连。" : "";
    public bool CanReconnectConfigured => ReconnectHint.Length == 0;
    public async Task ReconnectConfiguredAsync()
    {
        if (!CanReconnectConfigured) { Message = ReconnectHint; return; }
        await RunAsync(ReconnectAsync, "重新连接相机和 RCS");
    }
    public string LeftConnectionDiagnosis => CameraDiagnosis(Left);
    public string RightConnectionDiagnosis => CameraDiagnosis(Right);
    string CameraDiagnosis(SupplyStationPositionViewModel position)
    {
        if (!Fresh || Snapshot is not { } s) return "状态读取已中断。先恢复状态读取，再检查相机连接。";
        if (ParcelConnectionSetup.IsDeferred(s.Configuration.Effective, position.ReaderId))
            return "此相机暂未启用；可手动输入条码供包。需要扫码时填写连接参数，保存并重启。";
        var device = s.Devices?.SingleOrDefault(d => d.DeviceId == position.ReaderId);
        if (device is null) return "还没有收到相机状态，请检查相机设置并查看日志。";
        if (device.Health == DeviceHealth.Unknown && device.Source.Contains("decoder=Unavailable", StringComparison.Ordinal))
        {
            var frameText = device.Source.Split(';').Select(x => x.Trim()).FirstOrDefault(x => x.StartsWith("frames=", StringComparison.Ordinal));
            return long.TryParse(frameText?[7..], out var frames) && frames > 0
                ? $"已收到相机图像（{frames} 帧），但尚未接入条码识别，暂不能供包。请检查识别组件。"
                : "相机已开始采图但还没有收到图像，条码识别也未就绪。请检查相机设置和识别组件。";
        }
        if (device.IsValid(DateTimeOffset.UtcNow)) return s.Configuration.Effective.Mode == RunMode.Simulation
            ? "当前为模拟连接；真实相机尚未验证。" : "相机已连接。";
        return device.Health switch
        {
            DeviceHealth.Connecting or DeviceHealth.Reconnecting => "正在建立相机连接。请等待；持续未连接时检查地址、供电和网络。",
            DeviceHealth.Stopped or DeviceHealth.Stopping => "相机连接正在停止或已停止；请等待当前维护操作完成。",
            DeviceHealth.Disconnected => "相机离线，软件会自动重连。请检查供电、网线和连接参数。",
            DeviceHealth.Faulted => "相机故障，具体原因见日志。",
            DeviceHealth.Ready => "相机状态长时间未更新。请检查网络，稍后会自动重新确认。",
            _ => "相机连接状态未知，请检查相机设置并查看日志。"
        };
    }
    public string LeftConnectionTime => CameraTime(Left);
    public string RightConnectionTime => CameraTime(Right);
    string CameraTime(SupplyStationPositionViewModel position) => Snapshot?.Devices?.SingleOrDefault(d => d.DeviceId == position.ReaderId) is { } d
        ? "状态更新：" + d.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "尚无状态更新时间";
    public string RcsConnectionDiagnosis
    {
        get
        {
            if (!Fresh || Snapshot is not { } s) return "状态读取已中断。先恢复状态读取，再检查 RCS。";
            if (s.Configuration.Effective.Wcs is not { } w || ParcelConnectionSetup.IsDeferred(s.Configuration.Effective, w.InstanceId))
                return "连接尚未配置。请填写 RCS 服务参数，保存并重启。";
            if (s.Configuration.Effective.Mode == RunMode.Simulation) return "当前为模拟连接；真实 RCS 尚未验证。";
            var health = s.Health.SingleOrDefault(h => h.InstanceId == w.InstanceId);
            if (health is null) return "还没有收到 RCS 状态，请检查服务地址并查看日志。";
            var now = DateTimeOffset.UtcNow;
            if (health.ConfirmedAt > now || health.ValidUntil <= now || health.ValidUntil <= health.ConfirmedAt)
                return "RCS 状态长时间未更新。请检查网络，稍后会自动重新确认。";
            if (!health.Ready) return "RCS 连接未就绪。请检查服务地址、服务运行情况和网络；具体故障见日志。";
            return health.RemoteConfirmation == RemoteConnectionConfirmation.ResponseReceived
                ? "RCS 心跳正常。"
                : "正在等待 RCS 心跳确认。";
        }
    }
    public string RcsConnectionTime => Snapshot?.Health.SingleOrDefault(h => h.InstanceId == Snapshot.Configuration.Effective.Wcs?.InstanceId) is { } h
        ? "状态更新：" + h.ConfirmedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "尚无状态更新时间";
    public bool HasConfigurationActivationFailure => Snapshot?.Configuration is { } c && (c.Failure is not null || c.Status == "ActivationFailed");
    public string ConfigurationActivationActionText => HasConfigurationActivationFailure ? "查看生效问题…" : "重启软件使设置生效…";
    public string ConfigurationActivationCompactText => HasConfigurationActivationFailure ? "设置未生效…" : "设置待重启…";
    public bool CanOpenConfigurationActivation => HasConfigurationActivationFailure ? CanStartOperation : CanRequestActivation;
    public string DiagnosticConfiguration => ConfigurationActivationOutcome;
    public string DiagnosticCapacity => Snapshot?.Capacity is { } c
        ? $"当前作业 {c.Unresolved}。历史待核对 {c.HistoricalUnknown} 条，可在记录中查看。"
        : "尚未取得容量信息";
    public string DiagnosticBlockers
    {
        get
        {
            if (!Fresh || Snapshot is not { } s) return "状态读取中断，请先恢复状态读取。";
            var reasons = new List<string>();
            if (MissingConnections.Length > 0) reasons.Add("连接参数未完成，请处理上方待配置项。");
            if (s.Paused) reasons.Add("维护处理中，等待当前操作完成。");
            if (s.Capacity?.AdmissionBlock is { } capacity) reasons.Add(ParcelInputReasons.ActionableNotice(capacity)!);
            if (s.BlockingReasons.Contains(nameof(ParcelInputBlockReason.InstallationNotReady))) reasons.Add(ParcelInputReasons.ActionableNotice(ParcelInputBlockReason.InstallationNotReady)!);
            if (s.Configuration.Confirmation?.Required == true) reasons.Add("当前设置尚未确认生效，请检查设置和启动状态。");
            if (s.BlockingReasons.Contains(nameof(ParcelInputBlockReason.ReceiptPersistencePending))) reasons.Add(ParcelInputReasons.ActionableNotice(ParcelInputBlockReason.ReceiptPersistencePending)!);
            if (s.Operations.Any(op => op.Wcs?.State == StageState.Dispatching)) reasons.Add(ParcelInputReasons.ActionableNotice(ParcelInputBlockReason.PreviousResultPending)!);
            if (s.ConfigurationActivationBlock is { } activation) reasons.Add(ParcelInputReasons.ActionableNotice(activation)!);
            if (s.Positions?.Any(p => p.CurrentOperation is { } id &&
                s.Operations.Any(o => o.Id == id && o.Wcs?.State is StageState.Unknown or StageState.Conflict)) == true)
                reasons.Add(ParcelInputReasons.ActionableNotice(ParcelInputBlockReason.PreviousResultUnconfirmed)!);
            if (RcsState == RcsConnectionState.Offline) reasons.Add("RCS 服务离线，请检查连接。");
            if (reasons.Count == 0 && s.BlockingReasons.Length > 0) reasons.Add("暂不能供包。请检查上方连接状态，或复制诊断信息发给维护支持人员。");
            return reasons.Count == 0 ? "没有影响供包的问题。" : string.Join("\n", reasons.Distinct(StringComparer.Ordinal));
        }
    }
    public string DiagnosticTechnicalSummary => string.Join("\n", new[] {
        "诊断信息（本机当前状态）", Station, ReadStatus, ConfigurationState, Health, CapacityState, BlockingReasons, Message,
        TechnicalPosition(Left), TechnicalPosition(Right) });
    static string TechnicalPosition(SupplyStationPositionViewModel p) => string.Join("\n", new[] {
        p.Heading, p.ReaderIdentity, p.DeviceStatus, p.BlockingReasons, p.ObservationIdentity,
        "扫描时间：" + p.ScanTime, "相机读到的全部条码：", p.RawCandidates, "发给 RCS 的条码：" + p.SelectedCode,
        p.SelectionSummary, "作业：" + p.OperationId, "请求：" + p.RequestId, p.OriginalResponsibility, p.ResultReason });
    void NotifyOperatorWorkspace()
    {
        operatorHeader = DescribeOperatorHeader();
        foreach (var name in new[] { nameof(OperatorStatusTone), nameof(ShowSetupGuidance), nameof(SetupHeading), nameof(SetupItems), nameof(SetupInstruction),
            nameof(OperatorStatus), nameof(StationAlertVisibility), nameof(OperatorNotice), nameof(ShowSupplyControlNotice), nameof(CanReconnectConfigured), nameof(ReconnectHint),
            nameof(LeftConnectionDiagnosis), nameof(RightConnectionDiagnosis), nameof(RcsConnectionDiagnosis),
            nameof(LeftConnectionTime), nameof(RightConnectionTime), nameof(RcsConnectionTime), nameof(HasConfigurationActivationFailure), nameof(ConfigurationActivationActionText), nameof(ConfigurationActivationCompactText), nameof(CanOpenConfigurationActivation), nameof(DiagnosticConfiguration), nameof(DiagnosticCapacity), nameof(DiagnosticBlockers) }) Changed(name);
    }
}
