using Ipc.Application.Contracts;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime
{
    DateTimeOffset? lastCleanup;
    DateTimeOffset? nextCleanup;
    string? cleanupDetail;
    string? cleanupState;
    DateTimeOffset? lastCleanupClock;
    long cleanupTicks;

    public async Task<StationCleanupStatus> ReadCleanupStatusAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try { Management.Require(); return CleanupStatusSnapshot(); }
        finally { gate.Release(); }
    }

    StationCleanupStatus CleanupStatusSnapshot()
    {
        var enabled = Effective.OperationsPolicy?.AutomaticHistoryCleanup == true;
        return new(enabled, enabled ? cleanupState ?? "尚未执行" : "未启用自动清理",
            lastCleanup, enabled ? nextCleanup : null, enabled ? cleanupDetail : null);
    }

    void TryAutomaticCleanup(DateTimeOffset now)
    {
        if (!definition.SupportsAutomaticHistoryCleanup || Effective.OperationsPolicy is not { AutomaticHistoryCleanup: true } policy ||
            configurationSaving || configuration!.Current.Confirmation?.Required != false || stopping.IsCancellationRequested)
            return;
        var ticks = TimeProvider.System.GetTimestamp();
        if (lastCleanupClock is { } prior && Math.Abs((now - prior - TimeProvider.System.GetElapsedTime(cleanupTicks, ticks)).TotalMinutes) > 5)
        {
            nextCleanup = now.AddDays(1);
            cleanupState = "等待系统时钟稳定";
        }
        lastCleanupClock = now;
        cleanupTicks = ticks;
        if (now < nextCleanup || TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(policy.TimeZoneId)).Hour < policy.CleanupHour)
            return;

        var days = Effective.Retention?.HistoryDays ?? SystemParameterDefaults.HistoryDays;
        foreach (var id in repository!.ArchiveExpiredSettled(definition, now.AddDays(-days)))
        {
            operations.Remove(id);
            releasedPlacements.Remove(id);
        }
        try
        {
            var result = repository.ExpireHistoryCore(definition, days, now, stopping.Token);
            lastCleanup = now;
            nextCleanup = result.Operations == 64 || result.Inputs == 256 ? now.AddMinutes(1) : now.AddDays(1);
            cleanupState = "本轮完成";
            cleanupDetail = $"已清理 {result.Operations} 条作业和 {result.Inputs} 条输入。";
            Diagnostic("维护", "自动历史清理完成", detail: cleanupDetail);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            nextCleanup = now.AddMinutes(15);
            cleanupState = "本轮未完成";
            cleanupDetail = error.Message;
            Diagnostic("维护", "自动历史清理未完成", "警告", error.ToString());
        }
    }
}
