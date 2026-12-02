using System.Runtime.Versioning;
using System.Text.Json;

namespace Ipc.Platform;

public static partial class WindowsDeploymentSetup
{
    [SupportedOSPlatform("windows")]
    public static void PruneOldVersions(string applicationId)
    {
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        if (!ExtensionSchema.IsId(applicationId)) throw new ArgumentException("Invalid application ID", nameof(applicationId));

        try
        {
            using var guard = new FileStream(Path.Combine(MachineRoot, "deployments", applicationId + ".lease"),
                FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (Current(applicationId) is not { LifecycleState: "Installed", PreviousDeployment: { } previous } current) return;
            var parent = Path.GetDirectoryName(Path.GetFullPath(current.ReleaseRoot))!;
            TrustedProgramRoots.RequireAncestors(parent);
            if (Path.GetFileName(parent) != "releases") return;
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current.ReleaseRoot, previous.ReleaseRoot };
            var currentDescriptor = Path.Combine(current.ReleaseRoot, "deployment-location.json");
            MachineRuntimePolicy.RequireProtectedEvidence(currentDescriptor);
            var cutoff = File.GetLastWriteTimeUtc(currentDescriptor);

            foreach (var directory in Directory.EnumerateDirectories(parent, applicationId + "-*").Take(256))
            {
                if (keep.Contains(directory)) continue;
                try
                {
                    var descriptor = Path.Combine(directory, "deployment-location.json");
                    MachineRuntimePolicy.RequireProtectedEvidence(descriptor);
                    if (File.GetLastWriteTimeUtc(descriptor) > cutoff || new FileInfo(descriptor).Length > 4 * 1024 * 1024) continue;
                    var old = Wire.Decode<DeploymentLocation>(File.ReadAllText(descriptor));
                    if (old.ApplicationId != applicationId || !directory.Equals(old.ReleaseRoot, StringComparison.OrdinalIgnoreCase) ||
                        !current.DataRoot.Equals(old.DataRoot, StringComparison.OrdinalIgnoreCase) ||
                        old.RuntimeAccountSid != current.RuntimeAccountSid || old.LifecycleState != "Installed") continue;

                    var cache = RequireMaintenanceCache(old);
                    if (cache.Equals(current.MaintenanceRoot, StringComparison.OrdinalIgnoreCase) ||
                        cache.Equals(previous.MaintenanceRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    using var programUse = DeploymentProgramUse.MaintainRoots([directory, cache]);
                    RequirePruneNotExecuting([directory, cache]);
                    var json = File.ReadAllText(old.InventoryFile!);
                    _ = ValidateInstalledInventory(old, json);
                    using var inventory = JsonDocument.Parse(json);
                    var files = inventory.RootElement.GetProperty("Files").EnumerateObject()
                        .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase);
                    ValidatePruneFiles([new(directory, files), new(cache, files)]);
                    foreach (var area in new[] { directory, cache })
                        foreach (var name in files.Keys)
                        {
                            var file = ResolvePruneFile(area, name);
                            if (File.Exists(file))
                            {
                                MachineRuntimePolicy.RequireProtectedEvidence(file);
                                using var idle = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
                            }
                        }

                    var remaining = CleanRemovalInventory(directory, [.. files.Keys], _ => false, reviewedHashes: files).Remaining
                        .Where(item => item != directory).ToArray();
                    if (remaining.Length != 0) throw new IOException("Program files remain: " + string.Join(", ", remaining));
                    remaining = CleanRemovalInventory(cache, [.. files.Keys], _ => false, reviewedHashes: files).Remaining
                        .Where(item => item != cache).ToArray();
                    if (remaining.Length != 0) throw new IOException("Maintenance files remain: " + string.Join(", ", remaining));
                    _ = CleanRemovalInventory(cache, ["installed-inventory.json"], _ => false);
                    _ = CleanRemovalInventory(directory, ["deployment-location.json"], _ => false);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or JsonException)
                { System.Diagnostics.Trace.TraceWarning("Old release retained at {0}: {1}", directory, error.Message); }
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        { System.Diagnostics.Trace.TraceWarning("Old release cleanup deferred for {0}: {1}", applicationId, error.Message); }
    }
}
