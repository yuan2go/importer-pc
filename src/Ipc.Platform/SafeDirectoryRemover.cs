using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Ipc.Platform;

public static class SafeDirectoryRemover
{
    internal sealed record Entry(string Path, bool IsDirectory);

    // The caller obtains allowed roots from the protected registration under its writer lease.
    internal static Entry[] Inspect(string path, IReadOnlyCollection<string> allowedRoots)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("删除只接受本站本地绝对路径。");
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetPathRoot(path) == path || !allowedRoots.Any(root => path.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("删除路径不属于本站安装登记。");
        InstallationIdentity.RequireIndependentPath(path);
        DeploymentPaths.RequireOrdinaryAncestors(path);

        var attributes = Attributes(path);
        if (attributes is null) return [];
        if (attributes.Value.HasFlag(FileAttributes.ReparsePoint) || !attributes.Value.HasFlag(FileAttributes.Directory))
            throw new InvalidDataException("目录已被替换，保留该位置：" + path);

        var entries = new List<Entry> { new(path, true) };
        for (var i = 0; i < entries.Count; i++)
        {
            if (!entries[i].IsDirectory) continue;
            DeploymentPaths.RequireOrdinaryAncestors(entries[i].Path);
            foreach (var child in Directory.EnumerateFileSystemEntries(entries[i].Path))
            {
                if (!TrustedProgramRoots.Contains(path, child))
                    throw new UnauthorizedAccessException("文件位于本站目录外：" + child);
                var observed = Attributes(child);
                if (observed is null) continue;
                if (observed.Value.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("检测到链接或挂载点，保留该目录：" + child);
                entries.Add(new(child, observed.Value.HasFlag(FileAttributes.Directory)));
            }
        }
        return entries.ToArray();
    }

    internal static string[] Remove(Entry[] entries)
    {
        var remaining = new List<string>();
        // The inspection orders parents before descendants, so reverse order removes leaves first.
        for (var i = entries.Length - 1; i >= 0; i--)
        {
            var entry = entries[i];
            try { RemoveEntry(entry.Path, entry.IsDirectory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { remaining.Add(entry.Path); }
        }
        return remaining.ToArray();
    }

    static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void RemoveEntry(string path, bool directory, string? expectedHash = null)
    {
        path = Path.GetFullPath(path);
        DeploymentPaths.RequireOrdinaryAncestors(path);
        if (!OperatingSystem.IsWindows())
        {
            if (directory) Directory.Delete(path, false);
            else
            {
                if (expectedHash is not null && Wire.FileHash(path) != expectedHash)
                    throw new InvalidDataException("清理前文件已变化：" + path);
                File.Delete(path);
            }
            return;
        }

        // Deny rename/write while checking and deleting this exact handle. The resolved path
        // comparison also rejects an ancestor exchanged for a junction after the initial scan.
        var extended = @"\\?\" + path;
        using var handle = Open(extended, 0x80010000, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error is 2 or 3) return;
            throw IoFailure(path, error);
        }
        if (!ReadAttributes(handle, 9, out var attrs, 8))
            throw IoFailure(path, Marshal.GetLastWin32Error());
        if ((attrs.Attributes & 0x400) != 0 || ((attrs.Attributes & 0x10) != 0) != directory)
            throw new InvalidDataException("删除目标类型已变化：" + path);
        var resolved = new StringBuilder(32768);
        var length = FinalPath(handle, resolved, (uint)resolved.Capacity, 0);
        if (length == 0 || length >= resolved.Capacity || !extended.Equals(resolved.ToString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("删除目标位置已变化：" + path);

        void Delete()
        {
            byte delete = 1;
            if (!SetDisposition(handle, 4, ref delete, 1)) throw IoFailure(path, Marshal.GetLastWin32Error());
        }

        if (expectedHash is null) Delete();
        else
        {
            using var input = new FileStream(handle, FileAccess.Read);
            if (Convert.ToHexString(SHA256.HashData(input)) != expectedHash)
                throw new InvalidDataException("清理前文件已变化：" + path);
            Delete();
        }
    }

    static IOException IoFailure(string path, int error) =>
        new IOException("暂时无法删除：" + path, unchecked((int)(0x80070000u | (uint)error)));

    [StructLayout(LayoutKind.Sequential)]
    struct FileAttributesAndTag { public uint Attributes; public uint ReparseTag; }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle Open(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] static extern bool ReadAttributes(SafeFileHandle handle, int kind, out FileAttributesAndTag attributes, uint size);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint FinalPath(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] static extern bool SetDisposition(SafeFileHandle handle, int kind, ref byte disposition, uint size);
}
