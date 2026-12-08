using System.Diagnostics;
using System.Runtime.InteropServices;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Platform;

internal static class MvsCalibrationRecoveryChecks
{
    internal static void Run()
    {
        const int width = 192, height = 128;
        var pixels = Enumerable.Range(0, width * height).Select(index => (byte)(90 + index % 11)).ToArray();
        var buffer = Marshal.AllocHGlobal(pixels.Length);
        try
        {
            Marshal.Copy(pixels, 0, buffer, pixels.Length);
            var presence = new MvsTrayPresence();
            var ticks = Stopwatch.GetTimestamp();
            void Sample(int gapMs)
            {
                ticks += gapMs * Stopwatch.Frequency / 1000;
                presence.Observe(buffer, width, height, ticks);
            }

            presence.Teach();
            Sample(1);
            Sample(500);
            Require(presence.Snapshot() is { Calibrating: true, Calibrated: false, StableFrames: 2 },
                "an exact 500ms gap stays within the teaching continuity window");

            Sample(501);
            Require(presence.Snapshot() is { Calibrating: false, Calibrated: false, Presence: TrayPresence.Unknown } failure &&
                failure.Status.Contains("画面不连续", StringComparison.Ordinal),
                "a 501ms gap fails teaching explicitly and withdraws empty-tray evidence");
            Sample(400);
            Sample(400);
            Require(presence.Snapshot() is { Calibrating: false, Calibrated: false, Presence: TrayPresence.Unknown },
                "later frames do not silently restart failed teaching");

            presence.Teach();
            Sample(1);
            Sample(400);
            Sample(399);
            Require(presence.Snapshot() is { Calibrating: true, Calibrated: false },
                "fresh teaching still needs the full 800ms continuous interval");
            Sample(1);
            Require(presence.Snapshot() is { Calibrating: false, Calibrated: true },
                "fresh teaching freezes the new reference at 800ms");
            Sample(150);
            Sample(150);
            Require(presence.Snapshot() is { Calibrated: true, Calibrating: false, Presence: TrayPresence.Absent },
                "the next valid empty confirmation reaches Absent after the explicit retry");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    static void Require(bool condition, string evidence)
    {
        if (!condition) throw new InvalidOperationException(evidence);
        Console.WriteLine("PASS CALIBRATION CONTINUITY " + evidence);
    }
}
