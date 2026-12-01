using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace Ipc.Platform;

public sealed record ManagementModeRpcRequest(string Action, string? Token = null, string? Password = null,
    string? RequestHash = null, ManagementModeDelegation? Grant = null, bool Consume = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? OperationSeconds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? NewPassword = null, ManagementPasswordRecoveryChallenge? Recovery = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ManagementExportPublication? Export = null);
public sealed record ManagementExportPublication(string Temporary, string Destination, long Length, string Sha256);
public sealed record ManagementModeRpcReply(JsonElement Value, string? Error = null, string? Code = null);
public sealed record ManagementModeSessionGrant(string SessionId, string Token, DateTimeOffset ExpiresAt);

public static partial class ManagementModeBroker
{
    public const int ProtocolVersion = 3;
    internal const int MaximumFrame = 16384;
    internal static async Task<byte[]> ReadFrame(Stream stream, CancellationToken token)
    {
        var prefix = new byte[4]; await stream.ReadExactlyAsync(prefix, token).ConfigureAwait(false);
        var size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (size is < 1 or > MaximumFrame) throw new InvalidDataException("认证请求超出长度限制。");
        var bytes = new byte[size]; await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false); return bytes;
    }
    internal static async Task WriteFrame(Stream stream, byte[] bytes, CancellationToken token)
    {
        if (bytes.Length is < 1 or > MaximumFrame) throw new InvalidDataException("认证响应超出长度限制。");
        var prefix = new byte[4]; System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        await stream.WriteAsync(prefix, token).ConfigureAwait(false); await stream.WriteAsync(bytes, token).ConfigureAwait(false); await stream.FlushAsync(token).ConfigureAwait(false);
    }
    internal static T Call<T>(string root, ManagementModeRpcRequest request, bool starting = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("管理模式授权服务需要Windows。");
        using var budget = new CancellationTokenSource(request.Action == "Status" && !starting ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", PipeName(root), PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation, HandleInheritability.None);
        try { pipe.ConnectAsync(starting ? 5000 : request.Action == "Status" ? 100 : 2000, budget.Token).GetAwaiter().GetResult(); }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        { throw new IOException("管理授权服务暂时不可用，请稍后重试；持续失败时请用完整安装包修复。原密码和配置保留。", error); }
        RequireServer(root, pipe.SafePipeHandle);
        WriteFrame(pipe, JsonSerializer.SerializeToUtf8Bytes(request), budget.Token).GetAwaiter().GetResult();
        var bytes = ReadFrame(pipe, budget.Token).GetAwaiter().GetResult();
        // DisconnectNamedPipe discards unread bytes. Acknowledge the complete frame
        // before the server reuses an instance, including rejected requests.
        pipe.WriteAsync(new byte[] { 1 }, budget.Token).AsTask().GetAwaiter().GetResult();
        var response = JsonSerializer.Deserialize<ManagementModeRpcReply>(bytes) ?? throw new InvalidDataException("认证服务响应无效。");
        if (response.Error is not null)
        {
            if (response.Code == "BootstrapRequiresInstaller") throw new ManagementModeBootstrapRequiredException(response.Error);
            if (response.Code == "Unauthorized") throw new UnauthorizedAccessException(response.Error);
            if (response.Code == "ExportInvalidData") throw new InvalidDataException(response.Error);
            if (response.Code == "ExportIoFailure") throw new IOException(response.Error);
            throw new InvalidOperationException(response.Error);
        }
        return response.Value.Deserialize<T>()!;
    }
}

public sealed class ManagementModeBootstrapRequiredException(string message) : UnauthorizedAccessException(message);

public sealed partial class LocalManagementMode
{
    bool remoteObserved, knownConfigured, remoteStatusKnown, knownLegacy, knownAvailable = true;
    bool Remote
    {
        get
        {
            if (serviceAuthority || !remoteObserved && !ManagementModeBroker.IsManaged(dataRoot)) return false;
            lock (sync) { if (!remoteObserved) { Revoke(); remoteObserved = true; } }
            return true;
        }
    }
    T Rpc<T>(ManagementModeRpcRequest request)
    {
        string token;
        lock (sync)
        {
            if (expectedCommandSession.Value is { } expected && sessionId != expected)
                throw new UnauthorizedAccessException("原管理会话已更换，拒绝借用其他窗口授权。");
            token = sessionSecret;
        }
        return ManagementModeBroker.Call<T>(dataRoot, request with { Token = token });
    }
    readonly object remoteStatusSync = new();
    ManagementModeStatus RemoteStatus()
    {
        // Serialize status transport reads. A reply for
        // an older token must not revoke a password grant established meanwhile.
        lock (remoteStatusSync)
        {
            string token; lock (sync) token = sessionSecret;
            try
            {
                var status = ManagementModeBroker.Call<ManagementModeStatus>(dataRoot, new("Status", Token: token));
                return ObserveRemoteStatus(token, status);
            }
            catch (UnauthorizedAccessException)
            {
                return ObserveRemoteStatus(token, new(knownConfigured, false, null, knownLegacy));
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return ObserveRemoteStatus(token, null);
            }
        }
    }
    internal ManagementModeStatus ObserveRemoteStatus(string token, ManagementModeStatus? status)
    {
        lock (sync)
        {
            if (token != sessionSecret) return CurrentRemoteGrant();
            remoteStatusKnown = true;
            if (status is null)
            {
                // A failed observation denies commands but is not a revocation receipt.
                knownAvailable = false;
                return new(knownConfigured, false, null, knownLegacy, false);
            }
            knownConfigured = status.Configured; knownLegacy = status.HasUnsupportedCredentials; knownAvailable = status.Available;
            if (!status.Authorized) Revoke();
            return status;
        }
    }
    ManagementModeStatus CurrentRemoteGrant() => new(knownConfigured, active && Now < expires, active ? expires : null, knownLegacy, knownAvailable)
    { SessionId = active ? sessionId : null };
    ManagementModeStatus? RemoteEnter(string password)
    {
        long intent; lock (sync) intent = ++managementIntent;
        var grant = Rpc<ManagementModeSessionGrant?>(new("Enter", Password: password));
        if (grant is null) return null;
        lock (sync)
        {
            if (intent != managementIntent) throw new UnauthorizedAccessException("管理操作已改变，本次较早的授权结果未采用，请重新验证。");
            Revoke(); revoked = new(); active = true; sessionSecret = grant.Token; enteredAt = grant.ExpiresAt - DefaultSessionLifetime; expires = grant.ExpiresAt;
            if (expires > Now) revoked.CancelAfter(expires - Now);
            sessionId = grant.SessionId; knownConfigured = true; knownLegacy = false; knownAvailable = true;
            return CurrentRemoteGrant();
        }
    }
    bool AdoptBrokerToken(string? token)
    {
        if (token is null || token.Length != 64) return false;
        lock (sync)
        {
            using var held = LockStore(); var s = Read();
            if (s.Credential is not null && s.SessionHash == ProofHash(token) && s.SessionExpires is { } ended && ended <= Now)
            {
                active = true; sessionId = s.SessionId ?? "";
                try { Save(s with { SessionHash = null, SessionId = null, SessionExpires = null, Delegations = [] }, "ManagementModeExpired"); }
                finally { Revoke(); }
                return false;
            }
            if (s.Credential is null || s.SessionId is null || s.SessionExpires is not { } until || until <= Now || s.SessionHash != ProofHash(token)) return false;
            active = true; sessionId = s.SessionId; credentialHash = s.Credential.Hash; sessionSecret = token; enteredAt = s.SessionEnteredAt ?? until - DefaultSessionLifetime; expires = until; return true;
        }
    }
    internal object? HandleBrokerRequest(ManagementModeRpcRequest request, bool installer, string? windowsSid = null, ManagementRecoveryCaller? recoveryCaller = null, Action<Action>? publishExport = null)
    {
        if (!serviceAuthority) throw new UnauthorizedAccessException("仅受保护管理模式服务可以处理此请求。");
        callerWindowsSid = windowsSid;
        var authenticated = AdoptBrokerToken(request.Token);
        switch (request.Action)
        {
            case "ProvisionUserRoot":
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                return WindowsStoragePaths.ProvisionUserRoot(windowsSid ?? throw new UnauthorizedAccessException("Windows调用身份缺失。"));
            case "PublishExport": return Commit(() => { (publishExport ?? throw new UnauthorizedAccessException("缺少导出调用身份。"))(RequireGrantDuringCommit); return true; });
            case "Status":
                var status = Status(); return authenticated ? status : status with { Active = false, ExpiresAt = null, SessionId = null };
            case "ConfigurePassword":
                if (!installer) throw new ManagementModeBootstrapRequiredException("首次设置管理密码须由Windows安装维护批准；进入管理模式仍须验证本次设置的密码。");
                ConfigurePassword(request.Password ?? ""); return true;
            case "ResetPassword": throw new UnauthorizedAccessException("共享恢复口令已停用，请使用Windows管理员恢复入口。");
            case "BeginPasswordRecovery":
                return IssueRecoveryChallenge(recoveryCaller ?? throw new UnauthorizedAccessException("缺少Windows调用身份。"));
            case "CompletePasswordRecovery":
                return CompleteRecoveryCore(request.Recovery ?? throw new UnauthorizedAccessException("缺少本站恢复确认。"),
                    request.Password ?? "", recoveryCaller ?? throw new UnauthorizedAccessException("缺少Windows调用身份。"));
            case "InspectPasswordRecovery":
                return InspectRecoveryCore(request.RequestHash ?? "", recoveryCaller ?? throw new UnauthorizedAccessException("缺少Windows调用身份。"));
            case "Enter":
                if (!Enter(request.Password ?? "")) return null;
                return new ManagementModeSessionGrant(sessionId, sessionSecret, expires);
            case "ValidateDelegation":
                ValidateDelegation(request.Grant ?? throw new UnauthorizedAccessException("维护授权缺失。"), request.RequestHash ?? "", request.Consume); return true;
            case "Exit": if (authenticated) Exit(); return true;
        }
        if (!authenticated) throw new UnauthorizedAccessException("请先进入管理模式；原授权已撤销或到期。");
        switch (request.Action)
        {
            case "Renew": Renew(); return new ManagementModeSessionGrant(sessionId, sessionSecret, expires);
            case "ChangePassword": ChangePassword(request.Password ?? ""); return true;
            case "Delegate": return Delegate(request.RequestHash ?? "");
            case "DelegateOperation": return DelegateOperation(request.RequestHash ?? "", TimeSpan.FromSeconds(request.OperationSeconds ?? 0));
            default: throw new InvalidDataException("不支持的管理模式操作。");
        }
    }
}
