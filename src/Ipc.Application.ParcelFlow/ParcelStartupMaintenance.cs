using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Platform.Storage;

namespace Ipc.Application.ParcelFlow;

// Application-owned offline operations. Only an explicit camera identity lookup
// enumerates the SDK; it never creates an acquisition handle or starts a runtime.
public sealed partial class ParcelStartupMaintenance(BusinessLaunch launch, FlowDefinition definition,
    Func<IParcelCapabilityFactory> factory, Action? requireAuthority = null, Func<string?>? authorizedActor = null) : IStartupMaintenance
{
    internal Func<string> MaintenanceWorkspace { get; set; } = MachineRuntimeSetup.CreateMaintenanceWorkspace;
    string Seed => Path.Combine(Path.GetFullPath(launch.ConfigurationDirectory), "business.json");
    readonly SemaphoreSlim identityGate = new(1, 1);
    IParcelCapabilityFactory? identityFactory;
    bool identityClosing;
    public Task<string> ReadCameraSerialAsync(string ip, string readerEngine) =>
        WithIdentityFactory(factory => factory.ReadCameraSerial(ip, readerEngine));

    public Task<DiscoveredCamera[]> DiscoverCamerasAsync(string readerEngine) =>
        WithIdentityFactory(factory => factory.DiscoverCameras(readerEngine));

    async Task<T> WithIdentityFactory<T>(Func<IParcelCapabilityFactory, T> read)
    {
        Authorize();
        await identityGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(identityClosing, this);
            identityFactory ??= factory();
            return await Task.Run(() => { Authorize(); return read(identityFactory); }).ConfigureAwait(false);
        }
        finally { identityGate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        await identityGate.WaitAsync().ConfigureAwait(false);
        try
        {
            identityClosing = true;
            if (identityFactory is not null) await identityFactory.DisposeAsync().ConfigureAwait(false);
            identityFactory = null;
        }
        finally { identityGate.Release(); }
    }
    void Authorize() { if (requireAuthority is not null) requireAuthority(); else LocalManagementMode.ForRoot(launch.DataRoot).Require(); }
    string Actor => authorizedActor?.Invoke() ?? LocalManagementMode.ForRoot(launch.DataRoot).Evidence?.AuditActor ?? Environment.UserName;
    static byte[] ReadBytes(string path)
    {
        RecoveryFiles.RequireOrdinaryAncestors(path);
        if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("Configuration exceeds maintenance quota");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > 4 * 1024 * 1024) throw new InvalidDataException("Configuration exceeds maintenance quota");
        return bytes;
    }
    static string Text(byte[] bytes) { using var reader = new StreamReader(new MemoryStream(bytes)); return reader.ReadToEnd(); }
    static string Hash(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    (ParcelConfiguration Seed, ConfigurationRevision<ParcelConfiguration>? Envelope, string Directory, string File, string Hash) ReadState(bool authorize = true)
    {
        if (authorize) Authorize();
        if (ProductDeploymentCatalog.Find(definition.Id)?.UsesStrictWindowsStorage == true)
        {
            InstallationIdentity.RequireDataRoot(launch.DataRoot);
            InstallationIdentity.RequireIndependentPath(launch.ConfigurationDirectory);
        }
        var seedMissing = !File.Exists(Seed);
        var seedBytes = seedMissing ? null : ReadBytes(Seed);
        var seed = seedBytes is null ? definition.InitialConfiguration() : Wire.Decode<ParcelConfiguration>(Text(seedBytes));
        var seedHash = seedBytes is null ? "MissingSeed:" + Wire.Hash(Wire.Encode(seed)) : Hash(seedBytes);
        // Reading an editor cannot require all runtime parameters to be valid.
        // Only the identity needed to locate the original authority is required here.
        if (seed.ApplicationId != definition.Id || !ExtensionSchema.IsId(seed.StationId) || !Enum.IsDefined(seed.Mode))
            throw new InvalidDataException("配置身份无法定位；可选择原配置/完整备份，不能猜测原业务目录");
        var directory = Path.GetFullPath(Path.Combine(launch.DataRoot, seed.Mode.ToString(), seed.StationId, definition.Id));
        RecoveryFiles.RequireOrdinaryAncestors(directory);
        var file = Path.Combine(directory, "configuration.json");
        if (!File.Exists(file))
        {
            if (File.Exists(Path.Combine(directory, definition.Id + ".db")))
                throw new InvalidDataException("原数据库存在但配置账缺失；保留原目录，通过完整备份恢复，不创建新账");
            return (seed, null, directory, file, seedHash);
        }
        var bytes = ReadBytes(file);
        var envelope = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(Text(bytes));
        RequireIdentity(seed, envelope.Effective);
        if (envelope.Pending is { } pending) RequireIdentity(seed, pending);
        return (seed, envelope, directory, file, Hash(bytes));
    }
    (ParcelConfiguration Seed, string File) LocateRecovery()
    {
        if (ProductDeploymentCatalog.Find(definition.Id)?.UsesStrictWindowsStorage == true)
        {
            InstallationIdentity.RequireDataRoot(launch.DataRoot);
            InstallationIdentity.RequireIndependentPath(launch.ConfigurationDirectory);
        }
        var seed = Wire.Decode<ParcelConfiguration>(Text(ReadBytes(Seed)));
        if (seed.ApplicationId != definition.Id || !ExtensionSchema.IsId(seed.StationId) || !Enum.IsDefined(seed.Mode) || seed.SchemaVersion != 3)
            throw new InvalidDataException("无法定位本站配置目录。");
        var directory = Path.GetFullPath(Path.Combine(launch.DataRoot, seed.Mode.ToString(), seed.StationId, definition.Id));
        RecoveryFiles.RequireOrdinaryAncestors(directory);
        return (seed, Path.Combine(directory, "configuration.json"));
    }

    (ConfigurationRevision<ParcelConfiguration> Prior, ConfigurationRevision<ParcelConfiguration>? Current, string Check)?
        ReadRecovery(ParcelConfiguration seed, string file)
    {
        var lastGood = ConfigurationRevisions<ParcelConfiguration>.LastGoodPath(file);
        if (!File.Exists(lastGood)) return null;
        var bytes = ReadBytes(lastGood);
        var prior = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(Text(bytes));
        RequireIdentity(seed, prior.Effective);
        if (prior is not { Status: "Effective", Pending: null, Confirmation.Required: false })
            throw new InvalidDataException("上次生效配置的记录无效。");
        var currentBytes = File.Exists(file) ? ReadBytes(file) : null;
        ConfigurationRevision<ParcelConfiguration>? current = null;
        if (currentBytes is not null)
        {
            try { current = ConfigurationRevisions<ParcelConfiguration>.ReadCurrentEnvelope(Text(currentBytes)); }
            catch (InvalidDataException) { /* Repair unreadable configuration under the original station identity. */ }
            if (current is not null) RequireIdentity(seed, current.Effective);
        }
        return (prior, current, Wire.Hash(Hash(bytes) + ":" + (currentBytes is null ? "missing" : Hash(currentBytes))));
    }

    public string? FindLastGoodConfiguration()
    {
        Authorize();
        var (seed, file) = LocateRecovery();
        return ReadRecovery(seed, file)?.Check;
    }

    public async Task RestoreLastGoodConfigurationAsync(string expected)
    {
        Authorize();
        var (seed, file) = LocateRecovery();
        var directory = Path.GetDirectoryName(file)!;
        using var owner = new ResourceLease(directory, ["application-owner"]);
        var locked = LocateRecovery();
        if (locked.File != file || Wire.Encode(locked.Seed) != Wire.Encode(seed))
            throw new InvalidOperationException("站点配置已变化，请重新检查。");
        var recovery = ReadRecovery(seed, file);
        if (recovery is null || recovery.Value.Check != expected)
            throw new InvalidOperationException("上次生效配置已变化，请重新检查。");
        var (prior, current, _) = recovery.Value;
        var database = Path.Combine(directory, definition.Id + ".db");
        if (File.Exists(database) && ReadVersionFromCopy(database) != ParcelRepository.CurrentStorageVersion)
            throw new InvalidDataException("业务库格式与当前版本不同。");
        var errors = definition.Validate(prior.Effective);
        if (errors.Length != 0) throw new InvalidDataException(string.Join("；", errors));
        await using var ports = factory();
        ports.ValidateStructure(ports.Normalize(prior.Effective));
        var restored = prior with
        {
            Revision = checked(Math.Max(prior.Revision + 1, current?.Revision ?? 0) + 1),
            Status = "ConfirmationRequired",
            Confirmation = prior.Confirmation! with { Required = true, State = "Required", Attempts = [], ConfirmedBy = null, ConfirmedAt = null }
        };
        Authorize();
        Wire.AtomicWrite(file, restored);
    }

    static void RequireIdentity(ParcelConfiguration original, ParcelConfiguration candidate)
    {
        if (original.ApplicationId != candidate.ApplicationId || original.StationId != candidate.StationId || original.Mode != candidate.Mode)
            throw new InvalidDataException("原Application、站和模式不能由启动修复改变");
        if (candidate.SchemaVersion != 3) throw new InvalidDataException("不得降级或摊平原拓扑");
    }
    public Task<StartupClassification> ClassifyAsync()
    {
        // Launch routing discloses no configuration values and creates no data/accounts.
        try { var state = ReadState(false); return Task.FromResult(new StartupClassification(state.Envelope is not null, true, [])); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return Task.FromResult(new StartupClassification(false, false, ["原配置不可读取，请由维护人员进入管理模式打开启动修复。", error.GetType().Name])); }
    }
    public async Task<StartupMaintenanceDocument> ReadAsync()
    {
        Authorize();
        await using var ports = factory();
        try
        {
            var state = ReadState();
            var candidate = state.Envelope?.Pending ?? state.Envelope?.Effective ?? state.Seed;
            var database = Path.Combine(state.Directory, definition.Id + ".db");
            if (File.Exists(database)) _ = ReadVersionFromCopy(database, displayOnly: true);
            _ = ports.Normalize(candidate); // Select the original mode's inventory without constructing ports.
            return new(candidate, ports.Catalog(), state.Hash,
                state.Envelope?.Revision ?? 0, state.Envelope is not null, state.Directory,
                ["离线维护：未启动设备或业务；保存只生成待生效修订。", .. (state.Envelope?.Failure is { } failure ? new[] { failure } : Array.Empty<string>())], state.Envelope?.Status ?? (File.Exists(Seed) ? "Seed" : "MissingConfiguration"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        { return new(null, ports.Catalog(), "", 0, false, null, [ex.Message, "原配置未载入，参数没有被清空。请核对下方原目录或查看诊断；程序修复不能转换原数据格式。原件保留，不能覆盖原账。"]); }
    }
    public async Task<BusinessReceipt> ValidateAsync(ParcelConfiguration candidate)
    {
        var state = ReadState();
        RequireIdentity(state.Envelope?.Effective ?? state.Seed, candidate);
        var errors = definition.Validate(candidate);
        if (errors.Length != 0) return new("Rejected", string.Join("; ", errors), state.Envelope?.Revision ?? 0);
        await using var ports = factory();
        candidate = ports.Normalize(candidate); ports.ValidateStructure(candidate);
        return new("Validated", "完整候选已静态校验；未启动设备、保存配置或改写数据库", state.Envelope?.Revision ?? 0);
    }
    public Task<StartupMaintenanceDocument> StageAsync(string expectedHash, ParcelConfiguration candidate, string reason) => StageCore(expectedHash, candidate, reason, false);
    public Task<StartupMaintenanceDocument> RepairInitialAsync(string expectedHash, ParcelConfiguration candidate, string reason) => StageCore(expectedHash, candidate, reason, true);
    public Task<StartupMaintenanceDocument> ResetToStartupBaselineAsync(string expectedHash)
    {
        var state = ReadState();
        if (state.Hash != expectedHash) throw new InvalidOperationException("配置已变化；请重新检查当前配置。");
        var baseline = state.Envelope?.Effective ?? state.Seed;
        if (state.Envelope?.Pending is null) return ReadAsync();
        return StageCore(expectedHash, baseline, "恢复本站启动基线", state.Envelope.Confirmation?.Required != false);
    }
    async Task<StartupMaintenanceDocument> StageCore(string expectedHash, ParcelConfiguration candidate, string reason, bool initialRepair)
    {
        Authorize();
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 1024) throw new InvalidDataException("填写1～1024字符的维护变更原因");
        var state = ReadState();
        if (state.Hash != expectedHash) throw new InvalidOperationException("配置已变化；重新读取并比较，不覆盖其他维护修改");
        RequireIdentity(state.Envelope?.Effective ?? state.Seed, candidate);
        // Bootstrap is explicit maintenance over a missing seed, never a repair over old data.
        if (state.Envelope is null && (state.Hash.StartsWith("MissingSeed:", StringComparison.Ordinal) || definition.Validate(state.Seed).Length > 0))
        {
            using var missingOwner = new ResourceLease(Path.GetFullPath(launch.ConfigurationDirectory), ["initial-configuration"]);
            if (ReadState().Hash != expectedHash) throw new InvalidOperationException("配置已由其他窗口改变；输入保留，重新读取比较");
            if (Directory.Exists(launch.DataRoot) && Directory.EnumerateFiles(launch.DataRoot, "*.db", SearchOption.AllDirectories).Any())
                throw new InvalidOperationException("数据根已有原业务库，缺少原种子不能创建新身份；选择原配置或恢复完整备份，当前参数输入保留");
            var bootstrapErrors = definition.Validate(candidate);
            if (bootstrapErrors.Length != 0) throw new InvalidDataException(string.Join("; ", bootstrapErrors));
            await using var bootstrapFactory = factory(); candidate = bootstrapFactory.Normalize(candidate);
            bootstrapFactory.ValidateStructure(candidate);
            // First configuration validates the candidate structure before any live device session is opened.
            var bootstrapOperation = Path.Combine(Path.GetFullPath(launch.ConfigurationDirectory), "startup-maintenance", Wire.Id());
            Directory.CreateDirectory(bootstrapOperation);
            if (File.Exists(Seed)) File.Copy(Seed, Path.Combine(bootstrapOperation, "original-business.json"), false);
            Wire.AtomicWrite(Path.Combine(bootstrapOperation, "operation.json"), new { Actor = Actor, Reason = reason, BeforeHash = expectedHash, CandidateHash = Wire.Hash(Wire.Encode(candidate)), Status = "InitialParametersPrepared", OriginalMissing = !File.Exists(Seed) });
            Authorize(); Wire.AtomicWrite(Seed, candidate);
            return await ReadAsync();
        }
        // The actual application-owner lease excludes live/starting instances.
        using var owner = new ResourceLease(state.Directory, ["application-owner"]);
        var locked = ReadState();
        if (locked.Hash != expectedHash) throw new InvalidOperationException("配置在获取所有权时变化；保留当前草稿并重新读取");
        var database = Path.Combine(state.Directory, definition.Id + ".db");
        if (File.Exists(database) && ReadVersionFromCopy(database) != ParcelRepository.CurrentStorageVersion)
            throw new InvalidDataException("原库不是当前格式；原文件保留，请使用全新数据目录");
        if (initialRepair) RequireInitialRepairClear(state.Directory, database);
        var errors = definition.Validate(candidate);
        if (errors.Length != 0) throw new InvalidDataException(string.Join("; ", errors));
        await using var ports = factory();
        candidate = ports.Normalize(candidate);
        ports.ValidateStructure(candidate);
        ParcelMachineOrigin.EnsureNew(state.Directory, state.Seed);
        var operation = Path.Combine(state.Directory, "startup-maintenance", Wire.Id()); Directory.CreateDirectory(operation);
        var source = state.Envelope is null ? Seed : state.File;
        using (var before = new FileStream(Path.Combine(operation, "original-configuration.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { before.Write(File.ReadAllBytes(source)); before.Flush(true); }
        var audit = new { At = DateTimeOffset.UtcNow, Reason = reason, BeforeHash = expectedHash, CandidateHash = Wire.Hash(Wire.Encode(candidate)), Actor = Actor, Status = "Prepared" };
        Wire.AtomicWrite(Path.Combine(operation, "operation.json"), audit);
        var revisions = new ConfigurationRevisions<ParcelConfiguration>(state.File, state.Seed, definition.Validate);
        if (initialRepair)
        {
            revisions.PrepareEffectiveConfirmation();
            revisions.RecoverInterruptedActivation();
            Authorize(); revisions.StageInitialRepair(revisions.Current.Revision, candidate, Actor, reason);
        }
        else { Authorize(); revisions.Stage(state.Envelope?.Revision ?? 0, candidate); }
        Wire.AtomicWrite(Path.Combine(operation, "operation.json"), new { audit.At, audit.Reason, audit.BeforeHash, audit.CandidateHash, audit.Actor, Status = "PendingRestart", AfterHash = Wire.FileHash(state.File) });
        return await ReadAsync();
    }
    int ReadVersionFromCopy(string database, bool displayOnly = false)
    {
        // Read-only SQLite can create sidecars. Check that the original DB/WAL pair stayed stable during
        // copying.
        var sources = new[] { database, database + "-wal" }.Where(File.Exists).ToArray();
        foreach (var source in sources) RecoveryFiles.RequireOrdinaryAncestors(source);
        var originalHashes = sources.ToDictionary(p => p, Wire.FileHash);
        // Merely displaying an existing configuration must not require Windows
        // elevation. This private read cache is never trusted as repair media.
        var scratch = displayOnly ? CreateReadInspectionWorkspace() : MaintenanceWorkspace();
        try
        {
            if (!ParcelStorageVolume.Plan(scratch, sources.Sum(p => new FileInfo(p).Length), 67108864).Fits)
                throw new IOException("维护临时卷空间不足以无写入检查原库；保留原库，可先选择完整备份恢复到容量充足的新卷");
            foreach (var source in sources) File.Copy(source, Path.Combine(scratch, Path.GetFileName(source)), false);
            if (sources.Any(p => Wire.FileHash(p) != originalHashes[p]) || File.Exists(database + "-wal") != originalHashes.ContainsKey(database + "-wal"))
                throw new IOException("读取期间原库发生变化；请关闭供包台后重新读取，原文件保留。");
            var copied = Path.Combine(scratch, Path.GetFileName(database));
            return ParcelRepository.ReadStorageVersion(copied, definition);
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }
    static string CreateReadInspectionWorkspace()
    {
        var root = OperatingSystem.IsWindows() && File.Exists(Path.Combine(WindowsStoragePaths.MachineRoot, "runtime-policy.json"))
            ? WindowsStoragePaths.UserRoot : Path.GetTempPath();
        var path = Path.Combine(root, "ipc-startup-read-" + Wire.Id());
        RecoveryFiles.RequireOrdinaryAncestors(path);
        if (OperatingSystem.IsWindows())
        {
            using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
            var acl = new System.Security.AccessControl.DirectorySecurity(); acl.SetAccessRuleProtection(true, false); acl.SetOwner(user.User!);
            foreach (var sid in new[] { user.User!, new System.Security.Principal.SecurityIdentifier("S-1-5-18"), new System.Security.Principal.SecurityIdentifier("S-1-5-32-544") }.Distinct())
                acl.AddAccessRule(new(sid, System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            System.IO.FileSystemAclExtensions.Create(new DirectoryInfo(path), acl);
        }
        else Directory.CreateDirectory(path);
        return path;
    }
}
