using System.Diagnostics;

internal static class Diagnostic
{
    internal sealed record Options(string Command, string SdkDirectory, string? Ip, int CaptureSeconds, int TimeoutSeconds)
    {
        internal static Options Parse(string[] args)
        {
            var count = args.Length;
            var hasTimeout = count >= 2 && args[^2] == "--timeout-seconds";
            var timeout = hasTimeout ? int.Parse(args[^1], System.Globalization.CultureInfo.InvariantCulture) : 0;
            if (hasTimeout) count -= 2;
            if (count != 2 && count != 4 || args[0] is not ("--list" or "--connect") ||
                args[0] == "--list" && count != 2 || args[0] != "--list" && count != 4)
                throw new ArgumentException("--list SDK_DIRECTORY [--timeout-seconds 1..120] | --connect SDK_DIRECTORY CAMERA_IP SECONDS(1..60) [--timeout-seconds 1..120]");
            var capture = count == 4 ? int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : 0;
            if (count == 4 && capture is < 1 or > 60) throw new ArgumentException("Capture must be 1..60 seconds");
            if (!hasTimeout) timeout = capture + 30;
            if (timeout is < 1 or > 120) throw new ArgumentException("Overall timeout must be 1..120 seconds");
            if (!Path.IsPathFullyQualified(args[1]) || !Directory.Exists(args[1])) throw new InvalidDataException("Explicit installed SDK directory required");
            return new(args[0], Path.GetFullPath(args[1]), count == 4 ? args[2] : null, capture, timeout);
        }
    }

    internal static async Task StopRetainingOwner(Func<Task> stop, Func<string> phase)
    {
        while (true)
        {
            try { await stop().ConfigureAwait(false); return; }
            catch (Exception ex)
            {
                Console.Error.WriteLine("STOP_FAILED phase=" + phase() + "; " + ex.GetType().Name + ": " + ex.Message +
                    "; ownership=retained; type retry-stop to retry original owner; process termination requires manual investigation");
                while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } line)
                    if (line == "retry-stop") goto Retry;
                // Redirected/closed stdin is not permission to release the owner.
                await Task.Delay(Timeout.InfiniteTimeSpan).ConfigureAwait(false);
            }
        Retry:;
        }
    }
}

internal sealed class DiagnosticDeadline : IDisposable
{
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly CancellationTokenSource cancel = new();
    readonly Timer timer;
    readonly Func<string> phase;
    readonly Action<string> output;
    readonly object gate = new();
    bool expired, disposed;
    internal DiagnosticDeadline(TimeSpan budget, Func<string> phase, Action<string> output)
    {
        this.phase = phase; this.output = output;
        timer = new Timer(_ => Expire(), null, budget, Timeout.InfiniteTimeSpan);
    }
    internal CancellationToken Token => cancel.Token;
    internal bool Expired { get { lock (gate) return expired; } }
    void Expire()
    {
        lock (gate)
        {
            if (disposed) return;
            expired = true;
            output($"OVERALL_TIMEOUT elapsedMs={clock.ElapsedMilliseconds}; phase={phase()}; nativeTermination=not-confirmed; ownership=retained-until-actual-stop");
            cancel.Cancel();
        }
    }
    internal void Stage(string name) { lock (gate) output($"PHASE {name}; elapsedMs={clock.ElapsedMilliseconds}; deadlineExpired={expired}"); }
    public void Dispose()
    {
        lock (gate) disposed = true;
        timer.Dispose(); cancel.Dispose();
    }
}
