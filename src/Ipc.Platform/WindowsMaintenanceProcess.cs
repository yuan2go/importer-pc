using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;

namespace Ipc.Platform;

public static class WindowsMaintenanceProcess
{
    [SupportedOSPlatform("windows")]
    public static async Task<int> RunElevatedAsync(string executable, IEnumerable<string> arguments,
        TimeSpan deadline, CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(executable))
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (cancellationToken.IsCancellationRequested) throw new MaintenanceCancelledException("维护已在启动前取消。");
        Process process;
        try
        {
            process = await Task.Run(() => Process.Start(start)).ConfigureAwait(false)
                ?? throw new IOException("Windows 未返回维护进程。");
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        { throw new MaintenanceCancelledException("已取消 Windows 管理员授权。"); }

        using (process)
        using (var timeout = new CancellationTokenSource(deadline))
        {
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error)
            { throw new InstallationOutcomeUnknownException("仍在等待 Windows 维护完成。请稍后重新读取安装状态。", error); }
            return process.ExitCode;
        }
    }
}
