using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Ipc.Platform;

public static class NativeSdkBoundary
{
    static readonly object gate = new();
    static readonly Dictionary<string, (string Hash, nint Handle)> loaded = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, FileStream> holds = new(StringComparer.OrdinalIgnoreCase);

    public static nint LoadBundledFiles(Assembly owner, string relativeDirectory, ExtensionFile[] files, string library, string[] preload)
    {
        if (!DeploymentPaths.SafePath(relativeDirectory) || files.Length is < 1 or > 64 ||
            files.Any(f => !DeploymentPaths.SafePath(f.Path) || Path.GetFileName(f.Path) != f.Path || !ExtensionSchema.IsHash(f.Sha256) || f.Length <= 0))
            throw new InvalidDataException("Invalid bundled SDK inventory");
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(owner.Location)!, relativeDirectory));
        var qualified = files.Select(f =>
        {
            var path = Path.Combine(root, f.Path);
            if (!File.Exists(path) || new FileInfo(path).Length != f.Length) throw new InvalidDataException("Bundled SDK missing/changed: " + f.Path);
            return new SdkFile(path, f.Sha256);
        }).ToArray();
        return LoadFiles(qualified, library, preload);
    }

    // This SDK reads its three support files from the working directory. Pin the
    // protected executable/release-root copies before any native initialization.
    public static void PinBundledWorkingConfiguration(Assembly owner, ExtensionFile[] files)
    {
        var directory = Path.GetFullPath(Environment.CurrentDirectory);
        var ownerRoot = Path.GetDirectoryName(Path.GetFullPath(owner.Location))!;
        if (!OperatingSystem.IsWindows() || files.Length is < 1 or > 8 ||
            files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
            files.Any(f => !DeploymentPaths.SafePath(f.Path) || Path.GetFileName(f.Path) != f.Path || f.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !ExtensionSchema.IsHash(f.Sha256) || f.Length <= 0) ||
            !string.Equals(directory, ownerRoot, StringComparison.OrdinalIgnoreCase) && !string.Equals(directory, Path.GetDirectoryName(ownerRoot), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Start MvCodeReader from the protected application/release directory; SDK support configuration is required");
        lock (gate)
            foreach (var item in files)
            {
                var path = Path.Combine(directory, item.Path);
                VerifyFile(new(path, item.Sha256));
                if (new FileInfo(path).Length != item.Length) throw new InvalidDataException("SDK support configuration changed: " + item.Path);
                if (!holds.ContainsKey(path)) holds.Add(path, new(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                if (!string.Equals(FileHash(path), item.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SDK support configuration changed during acquisition");
            }
    }

    internal static nint LoadFiles(SdkFile[] files, string library, string[] preload)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Vendor SDK boundary requires Windows x64");
        var dlls = files.Where(f => f.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (dlls.Length is < 1 or > 64 || dlls.Select(f => Path.GetFileName(f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != dlls.Length)
            throw new InvalidDataException("Native prerequisite file inventory is empty/ambiguous");
        var target = dlls.SingleOrDefault(f => Path.GetFileName(f.Path) == library) ?? throw new InvalidDataException("Qualified vendor entry DLL missing");
        var loadOrder = preload.Append(library).Select(name => dlls.SingleOrDefault(f => Path.GetFileName(f.Path) == name)
            ?? throw new InvalidDataException("Declared SDK transport lacks qualified installed bytes")).ToArray();
        var directory = Path.GetDirectoryName(target.Path)!;
        if (files.Length > 64 || files.Select(f => Path.GetFileName(f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
            !Path.IsPathFullyQualified(directory) || files.Any(f => !string.Equals(Path.GetDirectoryName(f.Path), directory, StringComparison.OrdinalIgnoreCase)) ||
            Directory.GetFiles(directory, "*.dll").Any(f => !dlls.Any(d => string.Equals(d.Path, f, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("Entire native DLL directory must be qualified together");
        lock (gate)
        {
            Dictionary<string, FileStream> acquired = new(StringComparer.OrdinalIgnoreCase);
            bool loadAttempted = false;
            try
            {
                foreach (var file in files)
                {
                    VerifyFile(file);
                    var native = file.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                    if (native)
                    {
                        using (var process = System.Diagnostics.Process.GetCurrentProcess())
                            foreach (System.Diagnostics.ProcessModule module in process.Modules)
                                if (string.Equals(module.ModuleName, Path.GetFileName(file.Path), StringComparison.OrdinalIgnoreCase) &&
                                    !string.Equals(FileHash(module.FileName), file.Sha256, StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidDataException("Another native DLL with the same basename is already loaded; restart with the qualified SDK");
                        if (loaded.TryGetValue(Path.GetFileName(file.Path), out var prior) && !string.Equals(prior.Hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Native DLL version conflict; controlled process restart required");
                    }
                    if (!holds.ContainsKey(file.Path)) acquired.Add(file.Path, new(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read));
                    if (!string.Equals(FileHash(file.Path), file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Native bytes changed during acquisition");
                    if (!native) continue; // SDK configuration is pinned too, never treated as a PE.
                    // Separate read cursor so reconnect cannot inherit PEReader's prior position.
                    using var inspection = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var pe = new System.Reflection.PortableExecutable.PEReader(inspection);
                    if (pe.PEHeaders.CoffHeader.Machine != System.Reflection.PortableExecutable.Machine.Amd64 || pe.HasMetadata)
                        throw new InvalidDataException("Only native AMD64 prerequisite DLLs are supported");
                }
                // Initialize only explicitly declared transports and the entry DLL;
                // unrelated vendor tools/codecs must not be initialized speculatively.
                foreach (var file in loadOrder)
                {
                    var name = Path.GetFileName(file.Path);
                    if (!loaded.ContainsKey(name))
                    {
                        loadAttempted = true;
                        var handle = NativeLibrary.Load(file.Path, typeof(NativeSdkBoundary).Assembly,
                            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
                        loaded.Add(name, (file.Sha256, handle));
                    }
                }
                return loaded[library].Handle;
            }
            finally
            {
                // Even a partially loaded native SDK cannot be safely hot-unloaded.
                foreach (var entry in acquired)
                    if (loadAttempted) holds.Add(entry.Key, entry.Value); else entry.Value.Dispose();
            }
        }
    }

    internal sealed record SdkFile(string Path, string Sha256);

    static string FileHash(string path)
    { using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); return Convert.ToHexString(SHA256.HashData(input)); }
    static void VerifyFile(SdkFile file)
    {
        if (!ExtensionSchema.IsHash(file.Sha256)) throw new InvalidDataException("Invalid SDK evidence hash");
        RequireFile(file.Path);
        if (!string.Equals(FileHash(file.Path), file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SDK evidence changed: " + System.IO.Path.GetFileName(file.Path));
    }
    static void RequireFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path)) throw new InvalidDataException("SDK evidence must be an existing absolute file");
        for (FileSystemInfo? current = new FileInfo(path); current is not null; current = current is FileInfo f ? f.Directory : ((DirectoryInfo)current).Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked SDK evidence/ancestor refused");
        MachineRuntimePolicy.RequireProtectedEvidence(path);
    }
}
