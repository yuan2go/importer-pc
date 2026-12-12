using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

// A pre-existing ledger or database needs its original machine claim to establish recovery custody.
internal static class ParcelMachineOrigin
{
    internal const string FileName = "machine-origin.bin";
    sealed record Origin(int SchemaVersion, string Application, string Station, RunMode Mode, string Directory, string Id, bool PortableSynthetic);
    static Origin ReadClaim(string file, ParcelConfiguration c)
    {
        var origin = Wire.Decode<Origin>(ProtectedDraftPayload.Read(file));
        if (origin.SchemaVersion != 1 || origin.Application != c.ApplicationId || origin.Station != c.StationId || origin.Mode != c.Mode || !Guid.TryParseExact(origin.Id, "N", out _) ||
            origin.PortableSynthetic != !OperatingSystem.IsWindows() || origin.PortableSynthetic && c.Mode != RunMode.Simulation ||
            !Path.IsPathFullyQualified(origin.Directory) || origin.Directory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("原机器来源或原目录身份不符；保留隔离，不能将复制目录当成原机。");
        return origin;
    }
    internal static void EnsureNew(string directory, ParcelConfiguration c)
    {
        var file = Path.Combine(directory, FileName);
        RecoveryFiles.RequireOrdinaryAncestors(file);
        // Existing ledgers must prove their own claim. Only an unclaimed
        // directory may receive a new identity, including during offline setup.
        if (ParcelStationDirectory.Inspect(directory, c.ApplicationId, c).Envelope is not null) return;
        string? runtimeSid = null;
        if (OperatingSystem.IsWindows() && File.Exists(Path.Combine(WindowsDeploymentSetup.MachineRoot, "runtime-policy.json")))
        {
            var policy = Path.Combine(WindowsDeploymentSetup.MachineRoot, "runtime-policy.json");
            MachineRuntimePolicy.RequireProtectedEvidence(policy);
            runtimeSid = Wire.Decode<MachineRuntimePolicy>(File.ReadAllText(policy)).RuntimeAccountSid;
        }
        ProtectedDraftPayload.Write(file, Wire.Encode(new Origin(1, c.ApplicationId, c.StationId, c.Mode, Path.GetFullPath(directory), Wire.Id(), !OperatingSystem.IsWindows())), c.Mode == RunMode.Simulation, runtimeSid);
        Require(directory, c);
    }
    internal static void Require(string directory, ParcelConfiguration c)
    {
        directory = Path.GetFullPath(directory);
        var file = Path.Combine(directory, FileName);
        RecoveryFiles.RequireOrdinaryAncestors(file);
        if (!File.Exists(file)) throw new InvalidDataException("缺少本站的机器身份文件，请检查原数据目录。");
        try
        {
            var origin = ReadClaim(file, c);
            if (!string.Equals(origin.Directory, directory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("机器身份属于其他数据目录，请使用本站登记的原目录。");
        }
        catch (System.ComponentModel.Win32Exception error)
        { throw new InvalidDataException("无法读取本站的 Windows 机器身份，请检查原设备和数据目录。", error); }
    }
}
