using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Assembly;

public static partial class ParcelStartupServices
{
    // Already elevated by the single-EXE installer or the invoking shell.
    public static async Task<int> RunQuietAsync(string[] args, string? mediaRoot = null)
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
            var media = command.Action == "Uninstall" ? null : DeploymentMedia.Inspect(mediaRoot ?? throw new ArgumentException("安装或修复须使用完整安装包。"), ApplicationId);
            (code, result) = await ExecuteQuietCommand(command, media).ConfigureAwait(false);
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
                    PresentationPreferences.SaveLanguage(ApplicationId, language);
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

    static async Task<(int Code, object Result)> ExecuteQuietCommand(InstallerCommandLine command, DeploymentMedia? media)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var installed = WindowsDeploymentSetup.Current(ApplicationId);
        if (command.Action == "Uninstall")
        {
            if (command.DataRoot is not null) throw new ArgumentException("卸载不接受dataRoot覆盖。");
            if (installed is null) return (0, new { Status = "AlreadyUninstalled" });
            var hash = Wire.FileHash(WindowsDeploymentSetup.Registration(ApplicationId));
            var receipt = WindowsDeploymentSetup.Uninstall(ApplicationId, hash, deleteData: false, RemoveShortcuts);
            return (receipt.Status == "Partial" ? 1603 : 0, receipt);
        }

        if (media is null) throw new ArgumentException("安装或修复须使用完整安装包。");
        if (command.Action == "Repair" && installed is not { LifecycleState: "Installed" })
            throw new ArgumentException("未安装时不能选择修复。");
        var data = (command.CleanOverwrite ? command.DataRoot ?? installed?.DataRoot : installed?.DataRoot ?? command.DataRoot)
            ?? InstallationIdentity.DefaultDataRoot;
        if (command.DataRoot is not null && !Path.GetFullPath(command.DataRoot).Equals(Path.GetFullPath(data), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("更新保留原数据根。");
        var program = installed is null ? InstallationIdentity.DefaultProgramRoot : Path.GetDirectoryName(Path.GetDirectoryName(installed.ReleaseRoot))!;
        ApplicationRootOwnership.RequireWindowsStorage(data, program);
        if (installed is { LifecycleState: "Installed" } && installed.SourceCommit == media.SourceCommit &&
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(data)).Equals(
                Path.TrimEndingDirectorySeparator(installed.DataRoot), StringComparison.OrdinalIgnoreCase) &&
            WindowsDeploymentSetup.MatchesInstalledOperation(installed, command.OperationId) &&
            DeploymentMedia.InventoryIdentity(DeploymentMedia.Inspect(installed.ReleaseRoot, ApplicationId)) == DeploymentMedia.InventoryIdentity(media))
        {
            WindowsDeploymentSetup.RepairSystemRegistration(ApplicationId, Wire.FileHash(WindowsDeploymentSetup.Registration(ApplicationId)), value => { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); CreateShortcuts(value, value.PreviousDeployment); });
            return (0, new { Status = "AlreadyInstalled", Location = installed });
        }
        var seed = Path.Combine(Path.GetTempPath(), "ipc-quiet-seed-" + Wire.Id());
        try
        {
            var prepared = PrepareInstallationConfiguration(installed, seed, data, command.CleanOverwrite ? media : null);
            var account = installed?.RuntimeAccountSid ?? MachineRuntimePolicy.SharedUsersSid;
            var plan = Review(media, account, data, prepared, null, [], false, program, default, command.CleanOverwrite) with
            {
                OperationId = command.OperationId,
                Shortcuts = installed?.Shortcuts is { } shortcuts
                    ? shortcuts with { AutoStart = DeploymentShortcuts.ReadAutoStart(installed, DeploymentShortcuts.CurrentUserStartupDirectory()) }
                    : new(true, true)
            };
            var cameraRuntime = await ExecuteBatchInstall(plan).ConfigureAwait(false);
            return (0, new { Status = "Completed", Location = WindowsDeploymentSetup.Current(ApplicationId), CameraRuntime = cameraRuntime });
        }
        finally
        {
            if (Directory.Exists(seed))
            {
                DeploymentPaths.RequireOrdinaryAncestors(seed);
                File.Delete(Path.Combine(seed, "business.json"));
                Directory.Delete(seed);
            }
        }
    }
}
