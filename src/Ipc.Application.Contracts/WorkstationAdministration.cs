using Ipc.Platform;
namespace Ipc.Application.Contracts;

public interface IManagementMode
{
    Task<ManagementModeStatus> ManagementModeStatusAsync();
    Task ConfigureManagementPasswordAsync(string password);
    Task<bool> EnterManagementModeAsync(string password);
    Task ExitManagementModeAsync();
    Task ChangeManagementPasswordAsync(string password);
    Task ResetManagementPasswordAsync(string newPassword) => throw new NotSupportedException("当前管理入口不支持Windows管理员密码恢复，请使用同版软件。");
    Task ResetManagementPasswordAsync(string retiredPassword, string newPassword) => throw new UnauthorizedAccessException("共享恢复口令已停用，请使用Windows管理员恢复入口。");
}
public interface IWorkstationAdministration
{
    Task<ManagementModeStatus?> EnterManagementSessionAsync(string password) => throw new NotSupportedException("当前管理入口不支持按窗口核验授权，请使用同版软件。");
    Task ExitManagementModeAsync(string expectedSessionId) => throw new NotSupportedException("当前管理入口不支持按窗口结束授权，请使用同版软件。");
    Task<ManagementModeStatus> RenewManagementModeAsync() => throw new NotSupportedException("当前管理入口不支持续期，请重新验证管理密码。");
    Task<ManagementModeStatus> ManagementModeStatusAsync();
    Task ConfigureManagementPasswordAsync(string password);
    Task<bool> EnterManagementModeAsync(string password);
    Task ExitManagementModeAsync();
    Task ChangeManagementPasswordAsync(string password);
    Task ResetManagementPasswordAsync(string newPassword) => throw new NotSupportedException("当前管理入口不支持Windows管理员密码恢复，请使用同版软件。");
    Task ResetManagementPasswordAsync(string retiredPassword, string newPassword) => throw new UnauthorizedAccessException("共享恢复口令已停用，请使用Windows管理员恢复入口。");
    Task<SoftwareLogPage> QueryLogsAsync(SoftwareLogQuery query, string? selection, int offset, CancellationToken token);
    Task<SoftwareLogContext> LogContextAsync(string selection, SoftwareLogLocation location, int before, int after, CancellationToken token);
    Task<long> ExportLogsAsync(string selection, string destination, bool allInRange, int context, CancellationToken token);
}
// Releasing a pinned read discloses no data and remains legal after revocation.
public interface ISoftwareLogSelectionLifetime
{
    void ReleaseLogSelection(string selection);
}
// Alternatives are ORed. Within an alternative, each populated field and each
// keyword group must match. Terms in one group are literal, case-insensitive alternatives.
public sealed record SoftwareLogMatch
{
    public string[] Sources { get; init; } = [];
    public string[] EventCodes { get; init; } = [];
    public string[][] KeywordGroups { get; init; } = [];
}

public sealed record SoftwareLogPreset(string Key, int Minutes, string[] Levels, SoftwareLogMatch[] Filters);

public sealed record SoftwareLogQuery(DateTimeOffset From, DateTimeOffset ToExclusive, string Keyword = "", bool Regex = false, string Level = "", string Source = "")
{
    public string[] Levels { get; init; } = [];
    public string[] Sources { get; init; } = [];
    public string[] EventCodes { get; init; } = [];
    public string[] Keywords { get; init; } = [];
    public SoftwareLogMatch[] AnyOf { get; init; } = [];
    public bool KeyEvents { get; init; }
    public string[] KeyEventSources { get; init; } = [];
    public string? OperationId { get; init; }
}
public sealed record SoftwareLogLocation(string FileId, long Line, string Hash, string File = "");
public sealed record SoftwareLogEntry(SoftwareLogLocation Location, string Source, DateTimeOffset? At, string Level, string Text)
{
    public string? OperationId { get; init; }
    public string? EventCode { get; init; }
}
public sealed record SoftwareLogPage(string Selection, SoftwareLogEntry[] Entries, bool HasMore, string[] Notices);
public sealed record SoftwareLogContext(SoftwareLogEntry[] Entries, string[] Notices);
