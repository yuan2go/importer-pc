namespace Ipc.Platform;

public static class DeploymentPaths
{
    public static void RequireOrdinaryAncestors(string path)
    {
        var full = Path.GetFullPath(path); var root = Path.GetPathRoot(full)!; var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { break; }
            catch (DirectoryNotFoundException) { break; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked deployment path refused: " + current);
        }
    }

    internal static bool SafePath(string? path)
    {
        if (path is null || path.Length is < 1 or > 200 || path.Any(c => c < 32 || c > 126 || "\\:<>\"|?*".Contains(c)) || path.StartsWith('/')) return false;
        return path.Split('/').All(p => p.Length is > 0 and <= 100 && p is not ("." or "..") &&
            !p.EndsWith('.') && !p.EndsWith(' ') && !new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(p.Split('.')[0], StringComparer.OrdinalIgnoreCase));
    }

}
