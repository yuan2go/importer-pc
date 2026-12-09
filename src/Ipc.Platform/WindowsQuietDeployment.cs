using System.Runtime.Versioning;

namespace Ipc.Platform;

public static class WindowsQuietDeployment
{
    public static async Task<int> RunAsync(string applicationId, string[] args,
        Func<InstallerCommandLine, Task<(int Code, object Result)>>? install = null)
    {
        FileStream? output = null;
        InstallerCommandLine? command = null;
        object result;
        int code;
        try
        {
            command = InstallerCommandLine.Parse(args);
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            MachineRuntimePolicy.RequireExtensionInstallerAuthority();
            var log = Path.GetFullPath(command.Log ?? Path.Combine(InstallationIdentity.DeploymentLogRoot, command.OperationId + "-" + Wire.Id() + ".log"));
            if (!string.Equals(Path.GetPathRoot(log), @"D:\", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("部署日志须使用 D 盘。");
            DeploymentPaths.RequireOrdinaryAncestors(log);
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            output = new FileStream(log, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            (code, result) = command.Action == "Uninstall"
                ? Uninstall(applicationId, command)
                : await (install ?? throw new ArgumentException("安装或修复须使用完整安装包。"))(command).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            code = QuietExitCode(error);
            result = new { Status = code == 1627 ? "Unknown" : "Failed", ErrorCode = error.GetType().Name, Message = DiagnosticText.Protect(error.Message) };
        }

        var summary = new { OperationId = command?.OperationId, ExitCode = code, Result = result, BusinessStarted = false };
        if (output is not null)
        {
            try
            {
                using (output)
                {
                    System.Text.Json.JsonSerializer.Serialize(output, summary);
                    output.Flush(true);
                }
            }
            catch (IOException error)
            {
                Console.Error.WriteLine("部署结果日志写入失败：" + DiagnosticText.Protect(error.Message));
                if (code == 0) code = 1627;
            }
        }
        Console.WriteLine(Wire.Encode(summary));
        if (code == 0 && command is { Action: "Install", Language: { } language } && OperatingSystem.IsWindows())
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (identity.User?.Value is not (null or "S-1-5-18" or "S-1-5-19" or "S-1-5-20"))
                    PresentationPreferences.SaveLanguage(applicationId, language);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            { Console.Error.WriteLine("无法保存安装语言：" + DiagnosticText.Protect(error.Message)); }
        }
        return code;
    }

    static int QuietExitCode(Exception error) => error switch
    {
        ArgumentException => 87,
        UnauthorizedAccessException => 740,
        InstallationOutcomeUnknownException => 1627,
        MaintenanceCancelledException => 1602,
        IOException when (error.HResult & 0xFFFF) is 32 or 33 => 1618,
        _ => 1603
    };

    [SupportedOSPlatform("windows")]
    static (int Code, object Result) Uninstall(string applicationId, InstallerCommandLine command)
    {
        var installed = WindowsDeploymentSetup.Current(applicationId);
        if (command.DataRoot is not null) throw new ArgumentException("卸载不接受dataRoot覆盖。");
        if (installed is null) return (0, new { Status = "AlreadyUninstalled" });
        var hash = Wire.FileHash(WindowsDeploymentSetup.Registration(applicationId));
        var receipt = WindowsDeploymentSetup.Uninstall(applicationId, hash, deleteData: false, DeploymentShortcuts.RemoveFromSystemFolders);
        return (receipt.Status == "Partial" ? 1603 : 0, receipt);
    }
}
