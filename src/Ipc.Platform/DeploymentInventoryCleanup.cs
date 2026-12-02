using System.Text.Json;

namespace Ipc.Platform;

public sealed record DeploymentVersionFiles(string Root, Dictionary<string, string> Files, int? ReviewedFileCount = null);
public sealed record DeploymentVersionRetention(string Root, string Reason);

public static partial class WindowsDeploymentSetup
{
    static void RequirePruneNotExecuting(IEnumerable<string> roots)
    {
        var areas = roots.ToArray();
        if (areas.Any(root => TrustedProgramRoots.Contains(root, AppContext.BaseDirectory)))
            throw new InvalidOperationException("此历史构建或缓存仍是当前维护宿主，保留全部原文件。");
        // Installed hosts have fixed executable names. Do not terminate them or
        // remove their not-yet-loaded files while a maintenance process is alive.
        foreach (var name in new[] { "Ipc.Assembly", "Ipc.Desktop", "Ipc.Desktop.Test", "Ipc.Operations.Desktop", "Ipc.Operations.Desktop.Test", "Ipc.Installer" })
        {
            var processes = System.Diagnostics.Process.GetProcessesByName(name);
            try
            {
                if (processes.Length > 128) throw new InvalidOperationException("维护进程超过核对预算，旧构建保留。");
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.HasExited) continue;
                        var executable = process.MainModule?.FileName ?? throw new InvalidOperationException("运行中维护宿主路径待核实，旧构建保留。");
                        if (areas.Any(root => TrustedProgramRoots.Contains(root, executable))) throw new InvalidOperationException("历史构建或缓存仍有运行进程，关闭原宿主后再清理。");
                    }
                    catch (System.ComponentModel.Win32Exception error) { throw new InvalidOperationException("无法核对运行中的维护宿主，旧构建保留。", error); }
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
    }

    internal static void ValidatePruneFiles(DeploymentVersionFiles[] areas, CancellationToken cancellationToken = default)
    {
        if (areas.Length is 0 or > 256 || areas.Select(a => Path.GetFullPath(a.Root)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != areas.Length)
            throw new InvalidDataException("清理目录数量或范围重复。");
        foreach (var area in areas)
        {
            DeploymentPaths.RequireOrdinaryAncestors(area.Root);
            if (!Path.IsPathFullyQualified(area.Root) || Path.GetPathRoot(area.Root) == Path.GetFullPath(area.Root) || area.Files.Count is 0 or > 16384 ||
                area.Files.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != area.Files.Count ||
                areas.Any(other => !ReferenceEquals(area, other) && TrustedProgramRoots.Contains(area.Root, other.Root)))
                throw new InvalidDataException("清理库存范围无效或重叠。");
            foreach (var file in area.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = ResolvePruneFile(area.Root, file.Key);
                if (!ExtensionSchema.IsHash(file.Value))
                    throw new InvalidDataException("清理文件路径或字节身份无效。");
                DeploymentPaths.RequireOrdinaryAncestors(full);
                if (Directory.Exists(full) || File.Exists(full) && Wire.FileHash(full, cancellationToken) != file.Value)
                    throw new InvalidDataException("旧文件已变化；删除前保留整个原清单。");
            }
        }
    }

    static string ResolvePruneFile(string root, string name)
    {
        if (name.Length > 1024 || !DeploymentPaths.SafePath(name)) throw new InvalidDataException("原清理文件路径无效。");
        var path = Path.GetFullPath(Path.Combine(root, name));
        if (!TrustedProgramRoots.Contains(root, path) || Path.GetFullPath(root).Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("原清理文件超出范围。");
        DeploymentPaths.RequireOrdinaryAncestors(path);
        return path;
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void RequireProtectedPruneFiles(DeploymentVersionFiles[] areas)
    {
        foreach (var area in areas)
        {
            InstallationIdentity.RequireIndependentPath(area.Root);
            DeploymentPaths.RequireOrdinaryAncestors(area.Root);
            if (Directory.Exists(area.Root)) TrustedProgramRoots.RequireAncestors(area.Root);
            foreach (var name in area.Files.Keys)
            {
                var file = ResolvePruneFile(area.Root, name);
                if (File.Exists(file)) MachineRuntimePolicy.RequireProtectedEvidence(file);
            }
        }
    }

    static DeploymentLocation[] ReadVersionReferences(string directory)
    {
        var files = Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal).Take(513).ToArray();
        if (files.Length > 512) throw new InvalidDataException("部署引用超过核对预算，所有版本保留。");
        long bytes = 0; var references = new List<DeploymentLocation>();
        foreach (var file in files)
        {
            MachineRuntimePolicy.RequireProtectedEvidence(file);
            bytes = checked(bytes + new FileInfo(file).Length);
            if (bytes > 16 * 1024 * 1024) throw new InvalidDataException("部署引用超过读取预算，所有版本保留。");
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            var value = document.RootElement;
            if (value.TryGetProperty("ApplicationId", out _) && value.TryGetProperty("ReleaseRoot", out _) && value.TryGetProperty("RuntimeAccountSid", out _))
                references.Add(Wire.Decode<DeploymentLocation>(value.GetRawText()));
            else if (ProductDeploymentCatalog.RestoreHandoffProducts.Any(id => Path.GetFileName(file).StartsWith(id + ".restore-", StringComparison.Ordinal)))
            {
                var intent = Wire.Decode<DeploymentRestoreIntent>(value.GetRawText()); ValidateRestoreIntent(intent);
                if (file != RestoreIntentFile(intent.ApplicationId, intent.OperationId)) throw new InvalidDataException("恢复引用不属于原操作。");
                var committed = File.Exists(RestoreCommitFile(intent.ApplicationId, intent.OperationId)) ? ReadRestoreCommit(intent.ApplicationId, intent.OperationId) : null;
                if (committed?.Status == "CompletedIsolated") continue;
                references.Add(intent.Source);
            }
        }
        return references.ToArray();
    }

}
