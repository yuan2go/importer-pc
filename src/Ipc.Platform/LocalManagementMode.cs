using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ipc.Platform;

public sealed record ManagementModeStatus(bool Configured, bool Active, DateTimeOffset? ExpiresAt, bool HasUnsupportedCredentials = false, bool Available = true)
{
    public bool Authorized => Active && ExpiresAt > DateTimeOffset.UtcNow;
    public string? SessionId { get; init; }
}

public sealed record ManagementModeEvidence(string SessionId, DateTimeOffset EnteredAt, DateTimeOffset ExpiresAt)
{
    [JsonIgnore] public string AuditActor => "management-mode." + SessionId;
}

public sealed class ManagementModeElevationRequiredException() : UnauthorizedAccessException("写入本站管理密码需要 Windows 管理员确认。");

public sealed class LocalManagementMode(string root)
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromMinutes(60);
    public const int CredentialSchemaVersion = 2;
    public const int AuthorityVersion = 4;
    const int Iterations = 600_000;
    const string CredentialFile = "management-mode.json";
    static readonly ConcurrentDictionary<string, LocalManagementMode> stores = new(StringComparer.OrdinalIgnoreCase);
    static readonly AsyncLocal<string?> expectedSession = new();
    readonly string dataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    readonly object sync = new();
    Store? grantCredential;
    string? sessionId;
    DateTimeOffset enteredAt, expires, lockedUntil;
    int failures;
    CancellationTokenSource revoked = new();
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;
    DateTimeOffset Now => Clock();

    sealed record Credential(string Salt, string Hash);
    sealed record Store(int SchemaVersion, Credential Credential, long CredentialRevision = 1);

    public static LocalManagementMode ForRoot(string root) => stores.GetOrAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), r => new(r));
    static string RootKey(string root) => Wire.Hash(WindowsStoragePaths.CanonicalDirectory(root)
        .TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant())[..24];

    internal static string ProtectedRoot(string root) => ProtectedRoot(root, WindowsStoragePaths.AdministratorRoot);
    internal static string ProtectedRoot(string root, string administratorRoot) => Path.Combine(administratorRoot, RootKey(root));

    string CredentialDirectory()
    {
        if (!OperatingSystem.IsWindows()) return Path.Combine(dataRoot, "security");
        DeploymentPaths.RequireOrdinaryAncestors(dataRoot);
        var directory = ProtectedRoot(dataRoot);
        if (Directory.Exists(directory) || File.Exists(directory) || ProductDeploymentCatalog.KnownManagedIds
            .Select(WindowsDeploymentSetup.Current).Any(d => d is not null &&
                Path.TrimEndingDirectorySeparator(d.DataRoot).Equals(dataRoot, StringComparison.OrdinalIgnoreCase)))
            return directory;
        return Path.Combine(dataRoot, "security");
    }

    [SupportedOSPlatform("windows")]
    internal static void Provision(string root)
    {
        MachineRuntimePolicy.RequireExtensionInstallerAuthority();
        DeploymentPaths.RequireOrdinaryAncestors(root);
        var directory = ProtectedRoot(root);
        var users = new SecurityIdentifier(MachineRuntimePolicy.SharedUsersSid);
        WindowsStoragePaths.PrepareProtectedDirectory(directory, users);
        var file = Path.Combine(directory, CredentialFile);
        if (!File.Exists(file)) return;
        MachineRuntimePolicy.RequireProtectedEvidence(file);
        // Earlier releases used the same salt/hash but allowed only the service to read it.
        new FileInfo(file).SetAccessControl(MachineRuntimeSetup.FileAcl(users));
    }

    public static void RequireProduction(string root)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (Read(ProtectedRoot(root), installed: true) is null)
            throw new InvalidOperationException("请先设置管理密码，再开始生产作业。");
    }

    static Store? Read(string directory, bool installed)
    {
        DeploymentPaths.RequireOrdinaryAncestors(directory);
        if (installed && OperatingSystem.IsWindows())
            MachineRuntimePolicy.RequireProtectedAcl(new DirectoryInfo(directory), null);
        var path = Path.Combine(directory, CredentialFile);
        try
        {
            _ = File.GetAttributes(path);
        }
        catch (FileNotFoundException) { return Missing(directory); }
        catch (DirectoryNotFoundException) when (!installed) { return Missing(directory); }
        if (installed) MachineRuntimePolicy.RequireProtectedEvidence(path);
        DeploymentPaths.RequireOrdinaryAncestors(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length > 1024 * 1024) throw new InvalidDataException("管理密码文件超出大小限制。");
        var value = JsonSerializer.Deserialize<Store>(input);
        try
        {
            if (value is not { SchemaVersion: CredentialSchemaVersion, CredentialRevision: > 0, Credential: { Salt: { } salt, Hash: { } hash } } ||
                Convert.FromBase64String(salt).Length != 32 || Convert.FromBase64String(hash).Length != 32)
                throw new InvalidDataException("管理密码文件格式无效。");
        }
        catch (FormatException error) { throw new InvalidDataException("管理密码文件格式无效。", error); }
        return value;
    }

    static Store? Missing(string directory)
    {
        if (new[] { "MODE-CONFIGURED", "administrators.json", "PROVISIONED" }.Any(n => File.Exists(Path.Combine(directory, n))))
            throw new InvalidDataException("管理密码文件缺失，请检查安装目录。");
        return null;
    }

    static Credential Create(string password)
    {
        if (password.Length is < 5 or > 256 || password.Any(char.IsControl))
            throw new InvalidDataException("管理密码须为5～256个字符，可使用纯数字，请勿包含控制字符。");
        var salt = RandomNumberGenerator.GetBytes(32);
        return new(Convert.ToBase64String(salt), Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32)));
    }

    static bool Verify(string password, Credential credential)
    {
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(credential.Salt), Iterations, HashAlgorithmName.SHA256, 32);
        try { return CryptographicOperations.FixedTimeEquals(actual, Convert.FromBase64String(credential.Hash)); }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }

    Store? Read()
    {
        var directory = CredentialDirectory();
        return Read(directory, OperatingSystem.IsWindows() && directory != Path.Combine(dataRoot, "security"));
    }

    void WritePassword(string password, bool first, long? expectedRevision = null, bool protectedOnly = false)
    {
        var directory = protectedOnly ? ProtectedRoot(dataRoot) : CredentialDirectory();
        var installed = OperatingSystem.IsWindows() && directory != Path.Combine(dataRoot, "security");
        if (protectedOnly && !installed) throw new PlatformNotSupportedException();
        if (installed && OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!identity.IsSystem && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new ManagementModeElevationRequiredException();
            MachineRuntimePolicy.RequireProtectedAcl(new DirectoryInfo(directory), null);
        }
        else Directory.CreateDirectory(directory);

        var credential = Create(password);
        var path = Path.Combine(directory, CredentialFile);
        DeploymentPaths.RequireOrdinaryAncestors(path);
        var leasePath = path + ".lock";
        DeploymentPaths.RequireOrdinaryAncestors(leasePath);
        using var lease = installed && OperatingSystem.IsWindows()
            ? new FileInfo(leasePath).Create(FileMode.OpenOrCreate, FileSystemRights.FullControl, FileShare.None, 4096,
                FileOptions.None, MachineRuntimeSetup.FileAcl(new(MachineRuntimePolicy.SharedUsersSid)))
            : new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var previous = Read(directory, installed);
        if (first ? previous is not null : previous is null || expectedRevision is not null && previous.CredentialRevision != expectedRevision)
            throw new UnauthorizedAccessException("管理密码已变化，请重新读取后再试。");

        var temporary = path + "." + Wire.Id() + ".new";
        try
        {
            using (var output = installed && OperatingSystem.IsWindows()
                ? new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096,
                    FileOptions.WriteThrough, MachineRuntimeSetup.FileAcl(new(MachineRuntimePolicy.SharedUsersSid)))
                : new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, new Store(CredentialSchemaVersion, credential, checked((previous?.CredentialRevision ?? 0) + 1)));
                output.Flush(true);
            }
            File.Move(temporary, path, true);
            if (!File.Exists(Path.Combine(directory, "MODE-CONFIGURED")))
                using (File.Create(Path.Combine(directory, "MODE-CONFIGURED"))) { }
            if (!installed) Record(first ? "ManagementPasswordConfigured" : "ManagementPasswordChanged");
            Revoke();
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public void ConfigurePassword(string password)
    {
        lock (sync) WritePassword(password, first: true);
    }

    public void ResetPasswordAsAdministrator(string password)
    {
        lock (sync) WritePassword(password, first: false, protectedOnly: true);
    }

    public long RequireCredentialRevision()
    {
        lock (sync)
        {
            Require();
            return grantCredential!.CredentialRevision;
        }
    }

    public void ChangePassword(string password)
    {
        lock (sync) WritePassword(password, first: false, expectedRevision: RequireCredentialRevision());
    }

    public void ChangePasswordAsAdministrator(string password, long expectedRevision)
    {
        lock (sync) WritePassword(password, first: false, expectedRevision, protectedOnly: true);
    }

    public bool Enter(string password) => EnterSession(password) is { Authorized: true };

    public ManagementModeStatus? EnterSession(string password)
    {
        if (password.Length > 256) return null;
        lock (sync)
        {
            var now = Now;
            if (lockedUntil > now) throw new UnauthorizedAccessException("管理密码连续验证失败，已暂时锁定；请5分钟后再试。");
            if (Read() is not { } current) return null;
            if (!Verify(password, current.Credential) || Read() != current)
            {
                if (++failures >= 5) { lockedUntil = now.AddMinutes(5); failures = 0; }
                Record("ManagementModeEnterFailed", "警告");
                return null;
            }
            failures = 0;
            Revoke();
            revoked.Dispose();
            revoked = new();
            grantCredential = current;
            sessionId = Wire.Id();
            enteredAt = Now;
            expires = enteredAt + DefaultSessionLifetime;
            revoked.CancelAfter(DefaultSessionLifetime);
            Record("ManagementModeEntered");
            return CurrentStatus(current);
        }
    }

    void Record(string action, string level = "信息")
    {
        try
        {
            RuntimeJournal.AppendMetadata(Path.Combine(dataRoot, "security", "diagnostics"),
                new { At = Now, Source = "管理模式", Level = level, Event = action, ModeSession = sessionId });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceWarning("Management event log could not be written: {0}", error.Message); }
    }

    void Revoke()
    {
        sessionId = null;
        grantCredential = null;
        if (!revoked.IsCancellationRequested) revoked.Cancel();
    }

    ManagementModeStatus CurrentStatus(Store? current)
    {
        if (sessionId is not null && (grantCredential != current || revoked.IsCancellationRequested || Now >= expires))
        {
            Record(Now >= expires || revoked.IsCancellationRequested ? "ManagementModeExpired" : "ManagementModeRevoked");
            Revoke();
        }
        var active = sessionId is not null && (expectedSession.Value is null || expectedSession.Value == sessionId);
        return new(current is not null, active, active ? expires : null) { SessionId = active ? sessionId : null };
    }

    public ManagementModeStatus Status()
    {
        lock (sync)
        {
            try { return CurrentStatus(Read()); }
            catch (InvalidDataException) { Revoke(); return new(false, false, null, true, false); }
            catch { Revoke(); throw; }
        }
    }

    public ManagementModeStatus InspectStatus() => Status();

    public ManagementModeEvidence? Evidence
    {
        get
        {
            lock (sync)
                return Status().Authorized && sessionId is { } id ? new(id, enteredAt, expires) : null;
        }
    }

    public ManagementModeEvidence? Capture(out CancellationToken authority)
    {
        lock (sync)
        {
            var grant = Evidence;
            authority = grant is null ? default : revoked.Token;
            return grant;
        }
    }

    public CancellationToken Require()
    {
        lock (sync)
        {
            if (!Status().Authorized) throw new UnauthorizedAccessException("请先验证管理密码，未保存的输入仍保留。");
            revoked.Token.ThrowIfCancellationRequested();
            return revoked.Token;
        }
    }

    public void Exit(string expectedSessionId)
    {
        lock (sync) if (sessionId == expectedSessionId) Revoke();
    }

    public void Exit()
    {
        lock (sync) Revoke();
    }

    public ManagementModeStatus Renew()
    {
        lock (sync)
        {
            Require();
            expires = Now + DefaultSessionLifetime;
            revoked.CancelAfter(DefaultSessionLifetime);
            return CurrentStatus(grantCredential);
        }
    }

    // Exit and session replacement use the same lock. Revocation before this
    // publication wins. After publication the caller must finish ownership transfer.
    public void PublishAuthorized(ManagementModeEvidence original, CancellationToken authority, Action publish)
    {
        lock (sync)
        {
            if (authority.IsCancellationRequested || original.SessionId != sessionId || !Status().Authorized ||
                authority != revoked.Token || authority.IsCancellationRequested)
                throw new InvalidOperationException("Original management session expired");
            publish();
        }
    }

    public void PublishExport(ExportPublication publication, string temporary, long length, string sha256)
    {
        lock (sync)
        {
            Require();
            publication.Publish(temporary, length, sha256, () => Require());
        }
    }

    public static string? ExpectedCommandSession => expectedSession.Value;
    public static IDisposable BindCommandSession(string session)
    {
        var previous = expectedSession.Value;
        expectedSession.Value = session;
        return new CommandSessionScope(previous);
    }

    sealed class CommandSessionScope(string? previous) : IDisposable
    {
        public void Dispose() => expectedSession.Value = previous;
    }
}
