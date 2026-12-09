using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Ipc.Installer;

sealed class InstallerPreparation
{
    string? workspace;
    static Stream Resource(string name) => System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidDataException(InstallerText.Get("Setup.MissingPayload"));
    readonly PayloadDescriptor descriptor;
    public InstallerPreparation()
    {
        using var metadata = Resource("Ipc.Installer.payload.json");
        descriptor = JsonSerializer.Deserialize<PayloadDescriptor>(metadata) ?? throw new InvalidDataException(InstallerText.Get("Setup.MissingMetadata"));
    }
    public async Task<string> PrepareAsync(IProgress<PreparationProgress>? progress, CancellationToken cancellation)
    {
        Cleanup();
        var root = Path.GetFullPath(Path.GetTempPath()); InstallerPayload.RequireOrdinaryAncestors(root);
        var path = Path.Combine(root, "ipc-installer-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(path) || File.Exists(path)) throw new IOException(InstallerText.Get("Setup.PreparingBusy"));
        var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) }.DistinctBy(sid => sid.Value))
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security); workspace = path;
        using var input = Resource("Ipc.Installer.payload.zip");
        return await Task.Run(() => InstallerPayload.PrepareAsync(input, descriptor, Path.Combine(path, "media"), progress, cancellation), cancellation);
    }
    public void Cleanup()
    {
        if (workspace is null) return;
        var full = Path.GetFullPath(workspace); var temporary = Path.GetFullPath(Path.GetTempPath());
        if (Path.GetDirectoryName(full) != temporary.TrimEnd(Path.DirectorySeparatorChar) || !Path.GetFileName(full).StartsWith("ipc-installer-", StringComparison.Ordinal))
            throw new IOException(InstallerText.Get("Setup.UnownedFolder"));
        InstallerPayload.RequireOrdinaryAncestors(full);
        if (Directory.Exists(full))
        {
            var pending = new Stack<string>(); pending.Push(full);
            while (pending.TryPop(out var directory))
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException(InstallerText.Get("Setup.LinkInPreparation") + full);
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                }
            Directory.Delete(full, true);
        }
        workspace = null;
    }
}
