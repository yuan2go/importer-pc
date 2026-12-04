using Ipc.Diagnostics;
using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime : IWorkstationAdministration, ISoftwareLogSelectionLifetime
{
    LocalManagementMode Management => LocalManagementMode.ForRoot(launch.DataRoot);
    SoftwareLogReader? logReader;
    SoftwareLogReader Logs { get { Management.Require(); if (stopped || stopping.IsCancellationRequested) throw new InvalidOperationException("软件正在停止，请重新启动后查询。"); return logReader ?? throw new InvalidOperationException("软件尚未启动"); } }
    void Diagnostic(string source, string action, string level = "信息", string? detail = null) => WriteRuntimeLog(source, action, detail, level);
    public Func<string, Task>? ManagementPasswordSetupApproval { get; set; }
    public Func<string, Task>? ManagementPasswordResetApproval { get; set; }
    public Func<string, long, Task>? ManagementPasswordChangeApproval { get; set; }
    Task<ManagementModeStatus>? managementStatusRead, managementStatusTail;
    public Task<ManagementModeStatus> ManagementModeStatusAsync()
    {
        lock (readOwnership)
        {
            if (stopping.IsCancellationRequested || disposed) throw new InvalidOperationException("运行正在停止，不能开始读取");
            // Multiple pages/timers observe one actual read. Observation cannot consume
            // either reserved command slot or build a background polling backlog.
            if (managementStatusRead is { IsCompleted: false }) return managementStatusRead;
            return managementStatusRead = managementStatusTail = ReadCurrentManagementStatusAsync(managementStatusTail is { IsCompleted: false } pending ? pending : null);
        }
    }
    async Task<ManagementModeStatus> ReadCurrentManagementStatusAsync(Task<ManagementModeStatus>? previous)
    {
        if (previous is not null)
            try { await previous.ConfigureAwait(false); } catch { /* A new read must recover a failed observation. */ }
        return await OwnedOperation(async token =>
        {
            if (BeforeManagementStatusRead is { } before) await before(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return Management.InspectStatus();
        }, managementStatusOperations, 1, default).ConfigureAwait(false);
    }
    void InvalidateManagementStatus() { lock (readOwnership) managementStatusRead = null; }
    public Task ConfigureManagementPasswordAsync(string password) => OwnedAdministration(async token =>
    { await new ParcelManagementMode(launch.DataRoot, ManagementPasswordSetupApproval).ConfigureManagementPasswordAsync(password).ConfigureAwait(false); InvalidateManagementStatus(); Diagnostic("管理模式", "管理密码已设置"); return true; });
    public async Task<bool> EnterManagementModeAsync(string password) => await EnterManagementSessionAsync(password).ConfigureAwait(false) is { Authorized: true };
    public Task<ManagementModeStatus?> EnterManagementSessionAsync(string password) => OwnedAdministration(async token =>
    {
        var grant = Management.EnterSession(password); var accepted = grant is { Authorized: true }; InvalidateManagementStatus();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Diagnostic("管理模式", accepted ? "已进入管理模式" : "管理密码验证失败", accepted ? "信息" : "警告");
            var evidence = grant is { Authorized: true, SessionId: { } id, ExpiresAt: { } until } ? new ManagementModeEvidence(id, until - LocalManagementMode.DefaultSessionLifetime, until) : null;
            repository?.Commit(null, accepted ? "ManagementModeEntered" : "ManagementModeEnterFailed", accepted ? Wire.Encode(new { Authorization = evidence, Operator = currentOperator }) : "Credential rejected");
            return grant;
        }
        finally { gate.Release(); }
    });
    public Task ExitManagementModeAsync()
        => OwnedAdministration(_ => { Management.Exit(); InvalidateManagementStatus(); InvalidatePresentation(); Diagnostic("管理模式", "已退出管理模式"); return Task.FromResult(true); });
    public Task ExitManagementModeAsync(string expectedSessionId)
        => OwnedAdministration(_ => { Management.Exit(expectedSessionId); InvalidateManagementStatus(); InvalidatePresentation(); return Task.FromResult(true); });
    public Task<ManagementModeStatus> RenewManagementModeAsync() => OwnedAdministration(async token =>
    {
        var status = Management.Renew(); InvalidateManagementStatus();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { repository?.Commit(null, "ManagementModeRenewed", Wire.Encode(new { status.SessionId, status.ExpiresAt, Operator = currentOperator })); }
        finally { gate.Release(); }
        InvalidatePresentation(); Diagnostic("管理模式", "管理模式已续期"); return status;
    });
    public Task ResetManagementPasswordAsync(string newPassword) => OwnedAdministration(async _ =>
    {
        await new ParcelManagementMode(launch.DataRoot, recoveryApproval: ManagementPasswordResetApproval)
            .ResetManagementPasswordAsync(newPassword).ConfigureAwait(false);
        InvalidateManagementStatus(); InvalidatePresentation(); Diagnostic("管理模式", "Windows管理员已重置密码，原授权已撤销"); return true;
    });
    public Task ResetManagementPasswordAsync(string retiredPassword, string newPassword) =>
        Task.FromException(new UnauthorizedAccessException("共享恢复口令已停用。"));
    public Task ChangeManagementPasswordAsync(string password) => OwnedAdministration(async _ =>
    {
        await new ParcelManagementMode(launch.DataRoot, changeApproval: ManagementPasswordChangeApproval)
            .ChangeManagementPasswordAsync(password).ConfigureAwait(false);
        InvalidateManagementStatus(); InvalidatePresentation(); Diagnostic("管理模式", "管理密码已修改，原授权已撤销"); return true;
    });
    public Task<SoftwareLogPage> QueryLogsAsync(SoftwareLogQuery query, string? selection, int offset, CancellationToken token)
        => OwnedRead(t => Logs.QueryAsync(query is { KeyEvents: true, KeyEventSources.Length: 0 }
            ? query with { KeyEventSources = [.. definition.KeySoftwareLogSources] } : query, selection, offset, t), token);
    public Task<SoftwareLogContext> LogContextAsync(string selection, SoftwareLogLocation location, int before, int after, CancellationToken token)
        => OwnedRead(t => Logs.ContextAsync(selection, location, before, after, t), token);
    public void ReleaseLogSelection(string selection) => logReader?.Release(selection);
    public async Task<long> ExportLogsAsync(string selection, string destination, bool allInRange, int context, CancellationToken token)
    { var count = await OwnedRead(t => Logs.ExportAsync(selection, destination, allInRange, context, t), token).ConfigureAwait(false); Diagnostic("日志", "日志导出完成", detail: "Records=" + count); return count; }
}
