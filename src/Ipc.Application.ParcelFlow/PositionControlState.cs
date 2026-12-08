using System.Collections.Concurrent;
using Ipc.Application.Contracts;

namespace Ipc.Application.ParcelFlow;

internal sealed class PositionControlState
{
    // The acquisition owner can read position mode independently of ParcelRuntime.gate.
    internal readonly ConcurrentDictionary<string, StationPositionState> Controls = new(StringComparer.Ordinal);

    // Caller must hold ParcelRuntime.gate outside the single-owner startup path.
    internal readonly HashSet<string> SuspendedReaders = new(StringComparer.Ordinal);

    internal StationPositionState Get(string position) => Controls.GetValueOrDefault(position)
        ?? new(position, StationPositionMode.Enabled, 0, null, null, null, null);
}
