#if FROZEN_MAINTENANCE_BOUNDARY
using System.IO;
using System.Runtime.Versioning;
using Ipc.Application.Contracts;
using Ipc.Assembly;
using Ipc.Platform;

[SupportedOSPlatform("windows")]
static class MaintenanceHelperWindows
{
    static void Check(string id, bool outcome, string detail)
    {
        if (!outcome) throw new InvalidOperationException(detail);
        Console.WriteLine("PASS PROTECTED HELPER " + id + " " + detail);
    }

    public static async Task Run(string mediaRoot, string root, string syntheticConfiguration)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" || Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("Disposable hosted Windows CI required.");
        var run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
        if (string.IsNullOrEmpty(run) || run.Length > 32 || !run.All(char.IsAsciiDigit) || WindowsStoragePaths.ProtectedAnchor != @"D:\ImporterPc.CI-" + run)
            throw new InvalidOperationException("The protected anchor must belong to this CI run.");
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        if (Path.GetPathRoot(root) != @"D:\" || WindowsDeploymentSetup.Current("sportmaster") is not null || Directory.Exists(root))
            throw new InvalidOperationException("New isolated installation root required.");

        var media = DeploymentMedia.Inspect(mediaRoot, "sportmaster");
        var seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
        File.Copy(syntheticConfiguration, Path.Combine(seed, "business.json"));
        var policyFile = Path.Combine(WindowsDeploymentSetup.MachineRoot, "runtime-policy.json");
        var sid = File.Exists(policyFile) ? Wire.Decode<MachineRuntimePolicy>(File.ReadAllText(policyFile)).RuntimeAccountSid : MachineRuntimePolicy.SharedUsersSid;
        var data = Path.Combine(root, "data");
        var request = ParcelStartupServices.Review(media, sid, data, seed, null, [], false, WindowsStoragePaths.ProgramRoot("ImporterPc.MaintenanceBoundary"))
            with { Shortcuts = new(false, false) };

        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try { _ = await ParcelStartupServices.InstallWithPreflightAsync(request, null, null, cancel.Token); throw new Exception("Cancelled launch was accepted."); }
            catch (MaintenanceCancelledException)
            {
                Check("H01", WindowsDeploymentSetup.Current("sportmaster") is null && !Directory.Exists(data), "cancellation before elevation preserves fresh-install state");
            }
        }

        var location = await ParcelStartupServices.InstallWithPreflightAsync(request);
        Check("H02", WindowsDeploymentSetup.ReadInstalledResult(request)?.ReleaseRoot == location.ReleaseRoot, "process exit and protected registration agree on the installed program");
        var launch = new BusinessLaunch(location.ConfigurationDirectory, data, null, null);
        var authority = ParcelStartupServices.ManagementMode(launch);
        var password = "Synthetic-" + Wire.Id();
        await authority.ConfigureManagementPasswordAsync(password);
        Check("H03", await authority.EnterManagementModeAsync(password), "protected LocalManagementMode authorizes with a PBKDF2 credential");
        await using var maintenance = ParcelStartupServices.Maintenance(launch);
        var original = await maintenance.ReadAsync();
        var changed = await maintenance.StageAsync(original.ConfigurationHash, original.Candidate! with
        { TimeoutMs = original.Candidate!.TimeoutMs + 1 }, "isolated maintenance test");
        var readback = await maintenance.ReadAsync();
        Check("H04", changed.ConfigurationHash != original.ConfigurationHash &&
            readback.ConfigurationHash == changed.ConfigurationHash && readback.Candidate?.TimeoutMs == original.Candidate!.TimeoutMs + 1,
            "configuration CAS mutation can be read back after the UAC process exits");
        var sentinel = Path.Combine(data, "synthetic-station-fact.txt");
        File.WriteAllText(sentinel, "synthetic original fact");
        var hash = Wire.FileHash(sentinel);
        var removed = await ParcelStartupServices.UninstallAsync(Wire.FileHash(WindowsDeploymentSetup.Registration("sportmaster")), false, null, default, media);
        Check("H05", removed.Status is "RemovedDataRetained" or "Partial" && Wire.FileHash(sentinel) == hash,
            "uninstall reports actual leftovers while the original station data survives");
        Wire.AtomicWrite(Path.Combine(root, "REMOVAL-RECEIPT.json"), removed);
        Console.WriteLine("COMPLETE PROTECTED HELPER");
    }
}
#endif
