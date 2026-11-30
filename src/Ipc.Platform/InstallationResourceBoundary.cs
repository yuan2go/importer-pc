using System.Text.Json.Nodes;

namespace Ipc.Platform;

// Disk ownership checks use the strict registration reader. Runtime lease discovery
// and configuration notices use only optional peer evidence.
public static class InstallationResourceBoundary
{
    internal static Func<DeploymentLocation?>? OtherInstallationForVerification { get; set; }
    internal static Func<string[]?>? LeaseRootsForVerification { get; set; }
    public static DeploymentLocation? OtherInstallation()
    {
        try { return ReadOtherInstallation(); }
        catch (Exception error) when (error is System.Text.Json.JsonException or UnauthorizedAccessException)
        { throw new InvalidDataException("另一实例的受保护登记无法核验，请先修复原安装记录。", error); }
    }
    static DeploymentLocation? ReadOtherInstallation()
    {
        if (OtherInstallationForVerification is { } read) return read();
        if (!OperatingSystem.IsWindows()) return null;
        var anchor = WindowsStoragePaths.ProtectedAnchorFor(!InstallationIdentity.IsTest);
        var application = ProductDeploymentCatalog.IsolatedWorkstation.ApplicationId;
        var file = Path.Combine(anchor, "Machine", "deployments", application + ".json");
        try { _ = File.GetAttributes(file); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        MachineRuntimePolicy.RequireProtectedEvidenceAt(file, anchor);
        if (new FileInfo(file).Length > 1024 * 1024) throw new InvalidDataException("另一实例的安装登记超过读取范围。");
        var location = Wire.Decode<DeploymentLocation>(File.ReadAllText(file));
        if (location.ApplicationId != application) throw new InvalidDataException("另一实例的安装身份无法核验。");
        return location;
    }

    static DeploymentLocation? TryReadOtherInstallation()
    {
        try { return OtherInstallation(); }
        catch (Exception error)
        {
            TracePeerReadFailure(error);
            return null;
        }
    }

    public static string[] ResolveSharedLeaseRoots()
    {
        if (LeaseRootsForVerification?.Invoke() is { } fixtures)
            return fixtures.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var roots = new List<string> { MachineRuntimePolicy.ResolveLeaseRoot(null) };
        if (OperatingSystem.IsWindows() && TryReadOtherInstallation() is { LifecycleState: "Installed" })
        {
            try
            {
                var anchor = WindowsStoragePaths.ProtectedAnchorFor(!InstallationIdentity.IsTest);
                var file = Path.Combine(anchor, "Machine", "runtime-policy.json");
                MachineRuntimePolicy.RequireProtectedEvidenceAt(file, anchor);
                if (new FileInfo(file).Length > 1024 * 1024)
                    throw new InvalidDataException("Peer runtime policy exceeds the read limit.");
                var policy = Wire.Decode<MachineRuntimePolicy>(File.ReadAllText(file));
                var expected = Path.Combine(anchor, "Machine", "leases");
                if (policy.SchemaVersion != 1 || string.IsNullOrWhiteSpace(policy.RuntimeAccountSid) ||
                    !Path.GetFullPath(policy.LeaseRoot).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Peer runtime lease directory does not match its policy.");
                DeploymentPaths.RequireOrdinaryAncestors(expected);
                MachineRuntimePolicy.RejectLinks(expected);
                MachineRuntimePolicy.RequireProtectedAcl(new DirectoryInfo(expected), policy.RuntimeAccountSid);
                using var entries = Directory.EnumerateFileSystemEntries(expected).GetEnumerator();
                _ = entries.MoveNext();
                roots.Add(expected);
            }
            catch (Exception error) { TracePeerReadFailure(error); }
        }
        return roots.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool TryDetectPeerSharedTargets(string? rcsTarget, IEnumerable<string> cameraIps)
    {
        try
        {
            var targets = ReadPeerTargets(TryReadOtherInstallation());
            return cameraIps.Any(targets.Ips.Contains) ||
                Uri.TryCreate(rcsTarget, UriKind.Absolute, out var endpoint) && endpoint.Scheme is "http" or "https" &&
                targets.Rcs.Any(peer => peer.Port == endpoint.Port && peer.IdnHost.Equals(endpoint.IdnHost, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error)
        {
            TracePeerReadFailure(error);
            return false;
        }
    }

    static void TracePeerReadFailure(Exception error) =>
        System.Diagnostics.Trace.TraceWarning("Optional peer installation evidence unavailable: {0}", error);

    static (HashSet<string> Ips, List<Uri> Rcs) ReadPeerTargets(DeploymentLocation? location)
    {
        if (location is null || location.LifecycleState == "Purged") return ([], []);
        var application = ProductDeploymentCatalog.IsolatedWorkstation.ApplicationId;
        if (location.ApplicationId != application) throw new InvalidDataException("另一实例的安装身份无法核验。");
        var configurations = new List<JsonObject>();
        long bytes = 0;
        var seed = Path.Combine(location.ConfigurationDirectory, "business.json");
        if (Exists(seed)) configurations.Add(ReadJson(seed, ref bytes));
        var count = 0;
        foreach (var mode in Enum.GetNames<RunMode>())
        {
            var root = Path.Combine(location.DataRoot, mode); DeploymentPaths.RequireOrdinaryAncestors(root);
            if (!Exists(root)) continue;
            foreach (var station in Directory.EnumerateDirectories(root))
            {
                if (++count > 128) throw new InvalidDataException("另一实例的站点范围无法核验。");
                var area = Path.Combine(station, application);
                var ledger = Path.Combine(area, "configuration.json");
                if (!Exists(ledger))
                {
                    if (Exists(Path.Combine(area, application + ".db"))) throw new InvalidDataException("另一实例的配置账缺失，不能确认设备归属。");
                    continue;
                }
                var envelope = ReadJson(ledger, ref bytes);
                configurations.Add(envelope["Effective"]?.AsObject() ?? throw new InvalidDataException("另一实例的已生效配置无法核验。"));
                if (envelope["Pending"] is { } pending) configurations.Add(pending.AsObject());
            }
        }
        if (configurations.Count == 0) throw new InvalidDataException("另一实例的配置不可读，先修复原配置再连接测试设备。");
        var ips = new HashSet<string>(StringComparer.Ordinal);
        var rcs = new List<Uri>();
        foreach (var config in configurations)
        {
            if ((int?)config["SchemaVersion"] != 3 || (string?)config["ApplicationId"] != application)
                throw new InvalidDataException("另一实例的配置不是当前 SM 格式，不能确认设备归属。");
            var primary = config["Reader"]?.AsObject() ?? throw new InvalidDataException("另一实例的相机配置无法核验。");
            var readers = config["Topology"]?["Readers"]?.AsArray();
            foreach (var reader in (readers?.Select(node => node?.AsObject() ?? throw new InvalidDataException("另一实例的相机列表无法核验。")) ?? []).Append(primary))
            {
                if (reader["Parameters"] is not JsonObject parameters)
                {
                    if ((string?)reader["Driver"] is "hikrobot-mvs-reader" or "hikrobot-mvs" or "hikrobot-idmvs")
                        throw new InvalidDataException("另一实例的相机身份参数无法核验。");
                    continue;
                }
                if ((string?)parameters["device.ip"] is { Length: > 0 } ip) ips.Add(ip);
            }
            var integration = config["Wcs"]?.AsObject() ?? throw new InvalidDataException("另一实例的 RCS 配置无法核验。");
            if ((string?)integration["Target"] is { Length: > 0 } target)
            {
                if (!Uri.TryCreate(target, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
                    throw new InvalidDataException("另一实例的 RCS 地址无法核验。");
                rcs.Add(endpoint);
            }
        }
        return (ips, rcs);
    }
    static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    static JsonObject ReadJson(string file, ref long bytes)
    {
        DeploymentPaths.RequireOrdinaryAncestors(file);
        var length = new FileInfo(file).Length; bytes = checked(bytes + length);
        if (length > 4 * 1024 * 1024 || bytes > 16 * 1024 * 1024) throw new InvalidDataException("另一实例的配置超过读取范围。");
        return JsonNode.Parse(File.ReadAllText(file))?.AsObject() ?? throw new InvalidDataException("另一实例的配置无法核验。");
    }
}
