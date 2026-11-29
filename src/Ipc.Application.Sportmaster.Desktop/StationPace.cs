using Ipc.Presentation.Wpf;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using Ipc.Application.Contracts;
namespace Ipc.Application.Sportmaster.Desktop;

// One bounded read per Application, shared by all its windows. UI never increments counts.
internal sealed class StationPace
{
    static readonly ConditionalWeakTable<IParcelApplication, StationPace> owners = new();
    readonly object gate = new(); Task<Value>? pending; long requested;
    internal sealed record Value(long At, long Total, double? PerMinute);
    public static Task<Value> Read(IParcelApplication application)
    {
        var owner = owners.GetValue(application, _ => new());
        lock (owner.gate)
        {
            if (owner.pending is { IsCompleted: false } || owner.pending is not null && Stopwatch.GetElapsedTime(owner.requested) < TimeSpan.FromSeconds(2)) return owner.pending;
            owner.requested = Stopwatch.GetTimestamp(); return owner.pending = owner.Load(application);
        }
    }
    async Task<Value> Load(IParcelApplication application)
    {
        if (application is not IStationSessionStatistics api) throw new NotSupportedException("当前业务没有统计能力");
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await api.ReadSessionStatisticsAsync(new(StationReportRange.CurrentShift, false), budget.Token);
        return new(Stopwatch.GetTimestamp(), result.Totals.Sum(b => b.Assigned), result.RecentAssignedPerMinute);
    }
}

public sealed partial class SupplyStationViewModel
{
    StationPace.Value? pace;
    bool showPace = true, paceSampled;
    public Visibility PaceVisibility => showPace && SelectedPage == "workstation" ? Visibility.Visible : Visibility.Collapsed;
    long? ShiftTotal => Fresh ? Snapshot?.CurrentShiftAssignments?.Values.Sum() ?? pace?.Total : null;
    public string PaceText => ShiftTotal is { } total
        ? UiText.Format("Work.Pace", total, pace?.PerMinute is { } rate ? UiText.Format("Work.PacePerMinute", rate) : "—")
        : UiText.Get(paceSampled ? "Work.PaceMissing" : "Work.PaceInitial");
    public string PaceCompact => ShiftTotal is { } total
        ? UiText.Format("Work.PaceCompact", total, pace?.PerMinute?.ToString("F1") ?? "—")
        : UiText.Get("Work.PaceCompactMissing");
    internal void SetPace(StationPace.Value? value)
    {
        paceSampled = true;
        pace = Fresh && value is not null && Stopwatch.GetElapsedTime(value.At) < TimeSpan.FromSeconds(6) ? value : null;
        NotifyPaceText();
    }
    internal void NotifyPaceText() { Changed(nameof(PaceText)); Changed(nameof(PaceCompact)); }
    internal void NotifyPaceVisibility() => Changed(nameof(PaceVisibility));
    internal void SetPaceVisibility(bool visible) { showPace = visible; Changed(nameof(PaceVisibility)); }
}
