using System.Diagnostics;
using System.Runtime.Versioning;

namespace Ipc.Platform;

public sealed record DesktopRecoveryOptions(bool Enabled = false, int RestartDelaySeconds = 30, int MaximumRestarts = 3,
    int HealthyResetSeconds = 900, int DumpCount = 2, int DumpType = 1)
{
    public void Validate()
    {
        if (RestartDelaySeconds is < 1 or > 3600 || MaximumRestarts is < 0 or > 10 || HealthyResetSeconds is < 60 or > 86400)
            throw new InvalidDataException("工作站重启设置超出支持范围。");
    }
}

public static class DesktopRecoverySupervisor
{
    public const int LoopBlockedExitCode = 77;

    [SupportedOSPlatform("windows")]
    public static bool StartForInstalledDesktop(DeploymentLocation location, string[] presentationArguments)
    {
        if (location.Recovery?.Enabled != true) return false;
        MachineRuntimePolicy.RequireRuntimeIdentity();
        ValidatePresentationArguments(presentationArguments);
        var start = DesktopStart(location, ["--supervise-desktop", location.ApplicationId, .. presentationArguments]);
        using var process = Process.Start(start) ?? throw new IOException("无法启动工作站重启守护。");
        return true;
    }

    public static async Task<bool> HandleAsync(string[] args)
    {
        if (args.FirstOrDefault() != "--supervise-desktop") return false;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (args.Length < 2 || ProductDeploymentCatalog.Find(args[1])?.UsesRecoveryEntry != true)
            throw new ArgumentException("未知的工作站守护入口。");
        ValidatePresentationArguments(args[2..]);
        MachineRuntimePolicy.RequireRuntimeIdentity();
        var location = WindowsDeploymentSetup.Current(args[1]);
        if (location is not { LifecycleState: "Installed", Recovery.Enabled: true }) { Environment.ExitCode = 0; return true; }
        var desktop = Path.Combine(location.ReleaseRoot, "desktop");
        if (!Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory)).Equals(desktop, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("工作站守护程序与当前安装不同。");

        ResourceLease owner;
        try { owner = new ResourceLease(MachineRuntimePolicy.ResolveLeaseRoot(null), ["desktop-watchdog:" + location.DataRoot]); }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) { Environment.ExitCode = 0; return true; }
        using (owner)
        {
            var policy = location.Recovery;
            policy.Validate();
            Environment.ExitCode = await WatchAsync(async () =>
            {
                var current = WindowsDeploymentSetup.Current(location.ApplicationId);
                if (current is not { LifecycleState: "Installed", Recovery.Enabled: true } || current.ReleaseRoot != location.ReleaseRoot) return 0;
                var start = DesktopStart(location, ["--recovery-child", "--config", location.ConfigurationDirectory, "--data-root", location.DataRoot, .. args[2..]]);
                using var child = Process.Start(start) ?? throw new IOException("无法打开工作站程序。");
                await child.WaitForExitAsync().ConfigureAwait(false);
                return child.ExitCode;
            }, (exit, limitReached) =>
            {
                try
                {
                    RuntimeJournal.AppendMetadata(Path.Combine(location.DataRoot, "security", "diagnostics"),
                        new { At = DateTimeOffset.UtcNow, Source = "进程守护", Event = limitReached ? "RestartLimitReached" : "DesktopExited", ExitCode = exit, location.SourceCommit });
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { Trace.TraceWarning("Desktop exit {0} could not be logged: {1}", exit, error.Message); }
            }, policy, TimeProvider.System).ConfigureAwait(false);
        }
        return true;
    }

    internal static async Task<int> WatchAsync(Func<Task<int>> runChild, Action<int, bool> report,
        DesktopRecoveryOptions policy, TimeProvider clock)
    {
        var failures = 0;
        var window = TimeSpan.FromSeconds(policy.HealthyResetSeconds);
        while (true)
        {
            var started = clock.GetTimestamp();
            var exit = await runChild().ConfigureAwait(false);
            if (exit == 0) return 0;
            if (clock.GetElapsedTime(started) >= window) failures = 0;
            var stop = exit == CrashDiagnostics.PermanentStorageExitCode || ++failures > Math.Min(3, policy.MaximumRestarts);
            report(exit, stop);
            if (stop) return LoopBlockedExitCode;
            await Task.Delay(TimeSpan.FromSeconds(policy.RestartDelaySeconds), clock).ConfigureAwait(false);
        }
    }

    internal static ProcessStartInfo DesktopStart(DeploymentLocation location, IEnumerable<string> args)
    {
        var path = Path.Combine(location.ReleaseRoot, "desktop", InstallationIdentity.DesktopExecutable);
        DeploymentPaths.RequireOrdinaryAncestors(path);
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return start;
    }

    static void ValidatePresentationArguments(string[] args)
    {
        if (args.Length > 6 || args.Length % 2 != 0) throw new ArgumentException("Invalid supervised presentation arguments");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i += 2)
            if (args[i] is not ("--view" or "--layout" or "--ui") || !seen.Add(args[i]) || args[i + 1].Length is < 1 or > 128 || args[i + 1].Any(char.IsControl))
                throw new ArgumentException("Invalid supervised presentation argument");
    }
}
