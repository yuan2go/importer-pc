using System.Collections.Concurrent;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

internal sealed class SmInductionState
{
    internal sealed record ArrivalCapture(string Generation, string Epoch, bool Ready, DateTimeOffset Until, string? Failure = null, long MinimumCaptureTicks = 0, string? BoundaryId = null);

    // Caller must hold ParcelRuntime.gate
    internal readonly Dictionary<string, SmParcelRound> Rounds = [];
    internal readonly Dictionary<string, string> CurrentRounds = [];
    internal readonly Dictionary<string, SmPositionCycle> Cycles = [];
    internal readonly Dictionary<string, CameraOriginalImage> RoundPictures = [];
    internal readonly HashSet<string> Executions = [];
    internal readonly Dictionary<string, CancellationTokenSource> SendWaits = [];
    internal readonly Dictionary<string, (long At, int Count)> Suppressed = [];
    internal readonly Dictionary<string, DateTimeOffset> PresenceTimes = [];
    internal readonly Dictionary<string, long> PresenceCaptureTicks = [];
    internal readonly Dictionary<string, long?> ContinuousPresence = [];
    internal readonly Dictionary<string, StationVehicleState> ArrivalConfirmations = [];
    internal readonly Dictionary<string, (string Generation, string Epoch, string Reference)> ArrivalVisualBaselines = [];
    internal readonly Dictionary<string, (long Revision, bool Included)> MembershipConfirmations = [];
    internal readonly HashSet<string> ArrivalBoundaryWorkers = [];

    // Reader callbacks access these caches independently of the business gate.
    internal readonly ConcurrentDictionary<string, int> ReadIntervals = new();
    internal readonly ConcurrentDictionary<string, ArrivalCapture> ArrivalCaptures = new();

    // Diagnostics retain the independently sampled counts without entering the gate.
    internal int ManagedExecutionCount => Executions.Count;
    internal int PendingSendWaitCount => SendWaits.Count;

    internal SmParcelRound? CurrentRound(string position) =>
        CurrentRounds.TryGetValue(position, out var id) ? Rounds.GetValueOrDefault(id) : null;

    internal SmPositionCycle Cycle(string position) =>
        Cycles.GetValueOrDefault(position) ?? new(position, false, TrayPresence.Unknown, null, 0, Wire.Id(), null);

    // Startup restores cycles before the runtime admits work.
    internal void RestoreCycle(SmPositionCycle cycle) => Cycles[cycle.PositionId] = cycle with { Presence = TrayPresence.Unknown };

    internal void ClearArrivalConfirmations()
    {
        MembershipConfirmations.Clear();
        ArrivalConfirmations.Clear();
        ArrivalCaptures.Clear();
    }

    // Call only after terminal drain. Each active dispatch owns and disposes its wait.
    internal void DisposeSendWaits()
    {
        foreach (var wait in SendWaits.Values) wait.Dispose();
        SendWaits.Clear();
    }
}
