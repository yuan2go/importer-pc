namespace Ipc.Platform;

// A checked release declaration, never permission to convert data or retry work.
public sealed record DeploymentRuntimeCompatibility(int SchemaVersion, int DataFormat, int ConfigurationSchema,
    int CredentialSchema, int ManagementProtocol, int RecoverySecurityEpoch, int LifecycleProtocol,
    string ApplicationContractVersion, string ProviderPolicySha256, string DependencyInventorySha256)
{
    public const int CurrentLifecycleProtocol = 7;
    public const string FileName = "deployment-compatibility.json";

    public void Validate(ApplicationRelease release)
    {
        if (SchemaVersion != 1 || DataFormat < 1 || ConfigurationSchema < 1 || CredentialSchema != LocalManagementMode.CredentialSchemaVersion ||
            ManagementProtocol != LocalManagementMode.AuthorityVersion || RecoverySecurityEpoch != release.RecoverySecurityEpoch || LifecycleProtocol != CurrentLifecycleProtocol ||
            !ExtensionSchema.IsVersion(ApplicationContractVersion) || !ExtensionSchema.IsHash(ProviderPolicySha256) ||
            ProviderPolicySha256 != release.CompatibilitySha256 || DependencyInventorySha256 != DependencyHash(release.Files))
            throw new InvalidDataException("程序兼容声明与原库存不一致，保留原件。");
    }

    public static string DependencyHash(IReadOnlyDictionary<string, string> files) => Wire.Hash(string.Join("\n", Dependencies(files)
        .OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "\t" + p.Value.ToUpperInvariant())));

    static IEnumerable<KeyValuePair<string, string>> Dependencies(IReadOnlyDictionary<string, string> files) =>
        files.Where(p => Path.GetExtension(p.Key).ToLowerInvariant() is ".dll" or ".exe" &&
            !Path.GetFileName(p.Key).StartsWith("Ipc.", StringComparison.OrdinalIgnoreCase));

    // Each declaration and all three file inventories must already be validated.
    internal static bool MatchesSharedWindowsLayout(ApplicationRelease shared, ApplicationRelease legacyConsole, ApplicationRelease legacyDesktop)
    {
        var desktop = Dependencies(legacyDesktop.Files).Where(file => !IsIdenticalDacAlias(file, legacyDesktop.Files))
            .ToDictionary(file => file.Key, file => file.Value, StringComparer.Ordinal);
        var common = Dependencies(shared.Files).ToArray();
        if (common.Length != desktop.Count || common.Any(file =>
            !desktop.TryGetValue(file.Key, out var hash) || !hash.Equals(file.Value, StringComparison.OrdinalIgnoreCase)))
            return false;

        // Fingerprint of the Wave 3.5 win-x64 dual-layout console (598263a8, .NET SDK 10.0.402).
        // The optional camera DLLs must also match across areas, so their variant
        // presence cannot hide a removed or changed dependency.
        const string legacyConsoleFingerprint = "CCD2A1BAEC4D76DBC8F583AC5DB4FC4A517B5EB68E0A48FCEC0BFEDB9A92CCF1";
        const string cameraArea = "vendor/hikrobot-mvid/";
        var console = Dependencies(legacyConsole.Files).Where(file => !IsIdenticalDacAlias(file, legacyConsole.Files))
            .ToDictionary(file => file.Key, file => file.Value, StringComparer.Ordinal);
        var platform = console.Where(file => !file.Key.StartsWith(cameraArea, StringComparison.Ordinal))
            .ToDictionary(file => file.Key, file => file.Value, StringComparer.Ordinal);
        if (DependencyHash(platform) != legacyConsoleFingerprint ||
            desktop.Keys.Any(name => name.StartsWith(cameraArea, StringComparison.Ordinal) && !console.ContainsKey(name)))
            return false;

        // A legacy console may use a different target asset from the same locked
        // package. Only the reviewed pairs can share the desktop copy.
        return console.All(file => desktop.TryGetValue(file.Key, out var hash) &&
                (hash.Equals(file.Value, StringComparison.OrdinalIgnoreCase) ||
                    ReviewedConsoleAsset(file.Key, file.Value.ToUpperInvariant(), hash.ToUpperInvariant())));
    }

    static bool IsIdenticalDacAlias(KeyValuePair<string, string> file, IReadOnlyDictionary<string, string> files) =>
        System.Text.RegularExpressions.Regex.IsMatch(file.Key, @"\Amscordaccore_amd64_amd64_[0-9.]+\.dll\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant) &&
        files.TryGetValue("mscordaccore.dll", out var canonical) && canonical.Equals(file.Value, StringComparison.OrdinalIgnoreCase);

    static bool ReviewedConsoleAsset(string name, string consoleHash, string desktopHash) => (name, consoleHash, desktopHash) is
        ("SQLitePCLRaw.provider.e_sqlite3.dll", "82238D46BCA0CA8B2D57C3EC6FD6F0BCBD7A2DC2F7343A5377E0469112DBA474",
            "04D57C32E7F780A9040776B8B0DC6BA59D42DFCC9363521AC4FD6B800B6DE500") or
        ("System.Diagnostics.EventLog.dll", "BF7BFB5F25AC87844C296605A5F0D91950E0B0F0F5E6EE00C2055EF2B7A20CDD",
            "73049175EB6A8C35736E4D44D49C0B9E11EE8E34A7A8E78067CF8A6803EF7DF0") or
        ("WindowsBase.dll", "ED60CBCA325489CDC1ED615F5F8F63AA213B5ED9FCFDA39C58E985A12D12C9FB",
            "1569EAFC8370E8F6AD29087BEDA0430EC04C08A339862341E20DAEDF9632A6AE");

    public static string? Incompatibility(DeploymentRuntimeCompatibility current, DeploymentRuntimeCompatibility target)
    {
        if (target.RecoverySecurityEpoch < RecoverySecurityPolicy.CurrentEpoch) return "上一版本低于当前安全下限。";
        if (current.DataFormat != target.DataFormat || current.ConfigurationSchema != target.ConfigurationSchema)
            return "上一版本不能读取当前数据或配置；程序回退不会还原旧数据库。";
        if (current.CredentialSchema != target.CredentialSchema || current.ManagementProtocol != target.ManagementProtocol ||
            current.LifecycleProtocol != target.LifecycleProtocol || target.LifecycleProtocol != CurrentLifecycleProtocol)
            return "上一版本的管理授权或维护协议不兼容。";
        if (current.ApplicationContractVersion != target.ApplicationContractVersion || current.ProviderPolicySha256 != target.ProviderPolicySha256)
            return "上一版本的业务或设备契约不兼容。";
        if (current.DependencyInventorySha256 != target.DependencyInventorySha256) return "上一版本的SDK或基础运行文件不同，不能直接回退。";
        return null;
    }
}
