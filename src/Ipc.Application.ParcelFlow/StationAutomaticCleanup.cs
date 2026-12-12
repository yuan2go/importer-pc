using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

internal sealed record RetentionCheckpoint(DateTimeOffset TrustedUtc, RetentionCursor? Cursor, DateTimeOffset? Completed, bool Suspended);

public sealed partial class ParcelRepository
{
    // DB14 already owns this ledger. One replaceable progress row, never a backup
    // certificate: automatic full backups before retention are not enabled (B16).
    const string CleanupCheckpointId = "automatic-retention-v1";
    internal RetentionCheckpoint? ReadRetentionCheckpoint()
    {
        using var c = db.CreateCommand();
        c.CommandText = "SELECT at,summary FROM parcel_retention_runs WHERE id=$id";
        c.Parameters.AddWithValue("$id", CleanupCheckpointId);
        using var row = c.ExecuteReader();
        if (!row.Read()) return null;
        var state = Wire.Decode<RetentionCheckpoint>(row.GetString(1));
        if (state.TrustedUtc == default || state.TrustedUtc.ToString("O") != row.GetString(0) ||
            state.Completed > state.TrustedUtc || state.Cursor is { Residents: < -1 } or { Archives: < -1 } or { Inputs: < -1 } or { Rounds: < -1 } or { Through: < 0 })
            throw new InvalidDataException("清理时间记录异常，请检查本站数据库。");
        return state;
    }
    internal void SaveRetentionCheckpoint(RetentionCheckpoint state, int days)
    {
        using var c = db.CreateCommand();
        c.CommandText = """
            INSERT INTO parcel_retention_runs(id,at,days,cutoff,backup_hash,summary)
            VALUES($id,$at,$days,$cutoff,'',$summary)
            ON CONFLICT(id) DO UPDATE SET at=excluded.at,days=excluded.days,cutoff=excluded.cutoff,summary=excluded.summary
            """;
        c.Parameters.AddWithValue("$id", CleanupCheckpointId);
        c.Parameters.AddWithValue("$at", state.TrustedUtc.ToString("O"));
        c.Parameters.AddWithValue("$days", days);
        c.Parameters.AddWithValue("$cutoff", state.TrustedUtc.AddDays(-days).ToString("O"));
        c.Parameters.AddWithValue("$summary", Wire.Encode(state));
        c.ExecuteNonQuery();
    }
}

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

    internal TimeProvider CleanupClock { get; set; } = TimeProvider.System;
    internal static readonly TimeSpan CleanupSlice = TimeSpan.FromMilliseconds(20);
    static readonly TimeSpan BacklogDelay = TimeSpan.FromMilliseconds(250);
    RetentionCheckpoint? checkpoint;

    void Remember(RetentionCheckpoint state, int days)
    {
        repository!.SaveRetentionCheckpoint(state, days);
        checkpoint = state;
    }

    bool TrustedMaintenanceClock(DateTimeOffset now, int days)
    {
        var ticks = CleanupClock.GetTimestamp();
        if (checkpoint is null)
        {
            try { checkpoint = repository!.ReadRetentionCheckpoint(); }
            catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException)
            {
                if (cleanupState is null) Diagnostic("维护", "清理时间记录异常", "警告", e.ToString());
                cleanupState = "自动清理已暂停";
                cleanupDetail = "清理时间记录异常，请检查本站数据库。";
                return false;
            }
            if (checkpoint is null) Remember(new(now, null, null, false), days);
            lastCleanup = checkpoint!.Completed;
            if (checkpoint.Cursor is not null) cleanupState = "正在分批清理";
            else if (lastCleanup is not null) cleanupState = "本轮完成";
            nextCleanup = checkpoint.Cursor is null ? lastCleanup?.AddDays(1) : null;
        }
        var prior = checkpoint.TrustedUtc;
        var elapsed = CleanupClock.GetElapsedTime(cleanupTicks, ticks);
        if (now < prior || now - prior > TimeSpan.FromHours(48) ||
            lastCleanupClock is { } previous && (now < previous || elapsed < TimeSpan.Zero ||
                (now - previous - elapsed).Duration() > TimeSpan.FromMinutes(5)))
        {
            if (!checkpoint.Suspended)
                Remember(checkpoint with { Suspended = true }, days);
            if (cleanupState != "等待系统时钟稳定")
                Diagnostic("维护", "自动清理已暂停", "警告", $"TrustedUtc={prior:O} CurrentUtc={now:O}");
            cleanupState = "等待系统时钟稳定";
            cleanupDetail = "系统时间异常，已暂停自动清理。请检查日期和时间同步。";
            nextCleanup = null;
            return false;
        }
        if (checkpoint.Suspended)
        {
            Remember(checkpoint with { Suspended = false, TrustedUtc = now }, days);
            nextCleanup = checkpoint.Cursor is null ? lastCleanup?.AddDays(1) : null;
            cleanupState = "等待清理时段";
            cleanupDetail = null;
        }
        else if (now - prior >= TimeSpan.FromMinutes(5))
            Remember(checkpoint with { TrustedUtc = now }, days);
        lastCleanupClock = now;
        cleanupTicks = ticks;
        return true;
    }

    // The monitor yields the gate before starting retention. One non-preemptible
    // SQLite commit or filesystem operation can exceed the cooperative deadline.
    async Task MaintainHistoryAsync()
    {
        var token = stopping.Token;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!definition.SupportsAutomaticHistoryCleanup || Effective.OperationsPolicy is not { AutomaticHistoryCleanup: true } policy ||
                configurationSaving || configuration!.Current.Confirmation?.Required != false || token.IsCancellationRequested)
                return;
            var budget = new RetentionBudget(CleanupClock, CleanupSlice, token);
            var now = CleanupClock.GetUtcNow();
            var days = Effective.Retention?.HistoryDays ?? SystemParameterDefaults.HistoryDays;
            if (!TrustedMaintenanceClock(now, days) || now < nextCleanup) return;
            if (checkpoint!.Cursor is null && TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById(policy.TimeZoneId)).Hour < policy.CleanupHour)
                return;
            if (checkpoint.Cursor is not { More: false })
            {
                var page = repository!.RetentionPage(definition, days, now, checkpoint.Cursor ?? new(), budget, token,
                    ids => RemoveArchivedFromRuntime(ids), RemoveHistoryOwner);
                Remember(checkpoint with { TrustedUtc = now, Cursor = page.Cursor }, days);
                cleanupDetail = $"本批检查 {page.Examined} 条，已清理 {page.Operations} 条作业、{page.Inputs} 条输入和 {page.Rounds} 条轮次证据。";
                cleanupState = "正在分批清理";
                nextCleanup = now + BacklogDelay;
                if (page.Cursor.More) return;
            }

            // Only the monitor owns the directory cursor. Use a separate read-only
            // SQLite connection, never the writer or a business object outside gate.
            var owner = repository!;
            gate.Release();
            bool moreFiles;
            try { moreFiles = owner.CleanupRetiredOriginalFrames(token.ThrowIfCancellationRequested); }
            finally { await gate.WaitAsync().ConfigureAwait(false); }
            if (moreFiles)
            {
                nextCleanup = now + BacklogDelay;
                return;
            }
            Remember(new(now, null, now, false), days);
            lastCleanup = now;
            nextCleanup = now.AddDays(1);
            cleanupState = "本轮完成";
            Diagnostic("维护", "自动历史清理完成", detail: cleanupDetail);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            nextCleanup = CleanupClock.GetUtcNow().AddMinutes(15);
            cleanupState = "本轮未完成";
            cleanupDetail = error.Message;
            Diagnostic("维护", "自动历史清理未完成", "警告", error.ToString());
        }
        finally { gate.Release(); }
    }
}
