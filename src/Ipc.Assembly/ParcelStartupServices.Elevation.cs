using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Ipc.Platform;

namespace Ipc.Assembly;

public static partial class ParcelStartupServices
{
    internal sealed record MaintenanceResult(string RequestSha256, int ExitCode, string? Output, string? Error);
    const int MaximumResultBytes = 8 * 1024 * 1024;

    public static bool Handle(string[] args)
    {
        if (args.FirstOrDefault() != "--startup-command") return false;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (args.Length != 3 || !ExtensionSchema.IsHash(args[2]) || !Path.IsPathFullyQualified(args[1]) ||
            !Path.GetFileName(args[1]).StartsWith("ipc-maintenance-", StringComparison.Ordinal) ||
            !args[1].EndsWith(".bin", StringComparison.Ordinal))
            throw new ArgumentException("维护请求路径或内容标识无效。");

        var path = Path.GetFullPath(args[1]);
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        DeploymentPaths.RequireOrdinaryAncestors(path);
        using var requestFile = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (requestFile.Length > MaximumResultBytes || Convert.ToHexString(SHA256.HashData(requestFile)) != args[2])
            throw new InvalidDataException("维护请求内容已变化。");
        var request = Wire.Decode<StartupMaintenanceRequest>(ProtectedDraftPayload.Read(path));
        using var initiator = Process.GetProcessById(request.InitiatorProcessId);
        if (initiator.HasExited || initiator.StartTime.ToUniversalTime().Ticks != request.InitiatorStartedTicks)
            throw new UnauthorizedAccessException("维护发起窗口已关闭或变化。");

        var result = ExecuteElevatedAsync(request, args[2]).GetAwaiter().GetResult();
        var recipient = (SecurityIdentifier)new FileInfo(path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))!;
        var output = path + ".result.json";
        DeploymentPaths.RequireOrdinaryAncestors(output);
        var acl = new FileSecurity();
        var administrator = new SecurityIdentifier("S-1-5-32-544");
        acl.SetAccessRuleProtection(true, false);
        acl.SetOwner(administrator);
        acl.AddAccessRule(new(administrator, FileSystemRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(new SecurityIdentifier("S-1-5-18"), FileSystemRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(recipient, FileSystemRights.Read, AccessControlType.Allow));

        var bytes = JsonSerializer.SerializeToUtf8Bytes(result);
        if (bytes.Length > MaximumResultBytes)
        {
            result = new(args[2], 4, null, "维护结果过大，请重新读取安装状态。");
            bytes = JsonSerializer.SerializeToUtf8Bytes(result);
        }
        using (var file = new FileInfo(output).Create(FileMode.CreateNew, FileSystemRights.FullControl,
            FileShare.Read, 4096, FileOptions.WriteThrough, acl))
        { file.Write(bytes); file.Flush(true); }
        Environment.ExitCode = result.ExitCode;
        return true;
    }

    static async Task<MaintenanceResult> ExecuteElevatedAsync(StartupMaintenanceRequest request, string hash)
    {
        try
        {
            if (!MediaCommand(request.Action)) RequireProtectedHelper(AppContext.BaseDirectory);
            if (RequiresManagementMode(request.Action))
            {
                var launch = request.Launch ?? throw new InvalidDataException("缺少本站安装路径。");
                var current = WindowsDeploymentSetup.Current(ApplicationId) ?? throw new InvalidDataException("安装登记缺失。");
                DeploymentMedia.RequireRuntimeLocation(current, current, launch.DataRoot, launch.ConfigurationDirectory);
            }
            using var execution = new MaintenanceExecution();
            var result = await ExecuteAsync(request, execution: execution).ConfigureAwait(false);
            return new(hash, 0, result, null);
        }
        catch (Exception error)
        {
            var message = DiagnosticText.Protect(error.Message);
            if (!string.IsNullOrEmpty(request.ManagementPassword))
                message = message.Replace(request.ManagementPassword, "•••", StringComparison.Ordinal);
            return new(hash, error is InstallationOutcomeUnknownException ? 4 : error is MaintenanceCancelledException ? 3 : 2,
                null, message);
        }
    }

    internal static string? CompleteElevatedResult(MaintenanceResult? result, string expectedHash, int exitCode)
    {
        if (result is null || result.RequestSha256 != expectedHash || result.ExitCode != exitCode)
            throw new InstallationOutcomeUnknownException("维护结果未返回或与本次请求不一致。请重新读取安装状态。");
        return exitCode switch
        {
            0 => result.Output,
            2 => throw new IOException(result.Error ?? "维护未完成。"),
            3 => throw new MaintenanceCancelledException(result.Error ?? "维护已取消。"),
            _ => throw new InstallationOutcomeUnknownException(result.Error ?? "维护结果未确认。")
        };
    }

    [SupportedOSPlatform("windows")]
    static MaintenanceResult? ReadElevatedResult(string path)
    {
        DeploymentPaths.RequireOrdinaryAncestors(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > MaximumResultBytes) throw new InvalidDataException("维护结果文件过大。");
        return JsonSerializer.Deserialize<MaintenanceResult>(input);
    }

    static async Task<string?> ElevateAsync(StartupMaintenanceRequest request, IProgress<WindowsInstallationStage>? progress = null,
        IProgress<MaintenanceProgress>? maintenanceProgress = null, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (cancellationToken.IsCancellationRequested) throw new MaintenanceCancelledException("维护已在启动前取消。");
        if (RequiresManagementMode(request.Action)) LocalManagementMode.ForRoot(request.Launch!.DataRoot).Require();

        var directory = Path.GetDirectoryName(typeof(ParcelStartupServices).Assembly.Location)!;
        var helper = Path.Combine(directory, "Ipc.Assembly.exe");
        if (!File.Exists(helper)) helper = Path.GetFullPath(Path.Combine(directory, "..", "app", "Ipc.Assembly.exe"));
        if (request.Action == "InstallWithPreflight") helper = Path.Combine(request.Deployment!.MediaRoot, "desktop", InstallationIdentity.DesktopExecutable);
        if (request.Action == "MediaUninstall") helper = Path.Combine(request.Deployment!.MediaRoot, "app", "Ipc.Assembly.exe");
        if (!MediaCommand(request.Action) && WindowsDeploymentSetup.Current(ApplicationId) is { } installed)
            helper = Path.Combine(installed.MaintenanceRoot ?? installed.ReleaseRoot, "app", "Ipc.Assembly.exe");
        DeploymentPaths.RequireOrdinaryAncestors(helper);
        foreach (var assembly in new[] { typeof(ParcelStartupServices).Assembly, typeof(MachineRuntimeSetup).Assembly })
            if (Wire.FileHash(Path.Combine(Path.GetDirectoryName(helper)!, Path.GetFileName(assembly.Location))) != Wire.FileHash(assembly.Location))
                throw new InvalidDataException("维护程序与当前版本不同，请使用同版安装介质。");
        if (!MediaCommand(request.Action)) RequireProtectedHelper(Path.GetDirectoryName(helper)!);

        var path = Path.Combine(Path.GetTempPath(), "ipc-maintenance-" + Wire.Id() + ".bin");
        var output = path + ".result.json";
        using var initiator = Process.GetCurrentProcess();
        request = request with { InitiatorProcessId = initiator.Id, InitiatorStartedTicks = initiator.StartTime.ToUniversalTime().Ticks };
        ProtectedDraftPayload.Write(path, Wire.Encode(request), false);
        var waiting = false;
        try
        {
            using var pinned = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var digest = Wire.FileHash(path);
            progress?.Report(WindowsInstallationStage.WaitingForAuthorization);
            maintenanceProgress?.Report(new(MaintenanceStage.Checking, null, null, false));
            waiting = true;
            var exit = await WindowsMaintenanceProcess.RunElevatedAsync(helper, ["--startup-command", path, digest],
                TimeSpan.FromMinutes(10), cancellationToken).ConfigureAwait(false);
            waiting = false;
            MaintenanceResult? result;
            try { result = ReadElevatedResult(output); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            { throw new InstallationOutcomeUnknownException("维护进程已退出，请重新读取安装状态。", error); }
            return CompleteElevatedResult(result, digest, exit);
        }
        catch (MaintenanceCancelledException) { waiting = false; throw; }
        finally
        {
            if (!waiting)
            {
                try { File.Delete(output); File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { Trace.TraceWarning("Maintenance temporary files retained: {0}", error.Message); }
            }
        }
    }
}
