using System.Text.Json;
namespace Ipc.Application.Contracts;

public static class SoftwareLogFacts
{
    static readonly string[] rcs = ["RCS", "WCS"];
    static readonly string[] rcsFaults = ["timeout", "timed out", "reject", "unknown", "超时", "拒绝", "拒收"];
    static readonly string[] cameras = ["camera", "hikrobot", "MVID", "MVS", "相机"];
    static readonly string[] cameraDrops = ["disconnect", "offline", "reconnect", "断线", "离线", "重连"];

    public static SoftwareLogEntry Enrich(SoftwareLogEntry entry)
    {
        try
        {
            using var document = JsonDocument.Parse(entry.Text); var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return entry;
            var code = root.TryGetProperty("Event", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            string? operation = ReadOperation(root);
            if (operation is null && root.TryGetProperty("Detail", out var detail))
            {
                if (detail.ValueKind == JsonValueKind.Object) operation = ReadOperation(detail);
                else if (detail.ValueKind == JsonValueKind.String && detail.GetString() is { Length: > 0 } body)
                { try { using var nested = JsonDocument.Parse(body); operation = ReadOperation(nested.RootElement); } catch (JsonException) { } }
            }
            return entry with { EventCode = code, OperationId = operation };
        }
        catch (JsonException) { return entry; }
    }
    static string? ReadOperation(JsonElement root)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("OperationId", out var op) && op.ValueKind == JsonValueKind.String && Guid.TryParseExact(op.GetString(), "N", out _) ? op.GetString() : null;
    public static bool Matches(SoftwareLogEntry entry, SoftwareLogQuery query)
        => (query.Level.Length == 0 || SameLevel(query.Level, entry.Level)) &&
           (query.Source.Length == 0 || entry.Source.Contains(query.Source, StringComparison.OrdinalIgnoreCase)) &&
           (query.Levels.Length == 0 || query.Levels.Any(level => SameLevel(level, entry.Level))) &&
           (query.Sources.Length == 0 || query.Sources.Contains(entry.Source, StringComparer.OrdinalIgnoreCase)) &&
           (query.OperationId is null || query.OperationId == entry.OperationId) &&
           MatchesTopic(entry, query.Topic) &&
           (!query.KeyEvents || CanonicalLevel(entry.Level) is "Error" or "Warning" || entry.Source is "相机调试" or "RCS请求" or "RCS结果" or "RCS心跳" or "相机识码" or "扫码与准入" or "扫码节奏" or "相机通信" or "设备通信" or "参数" or "管理模式" or "管理中心" or "供包状态" or "原图留档" or "作业页面" or "投递位启停" or "作业" or "存储" or "业务控制");

    static bool MatchesTopic(SoftwareLogEntry entry, SoftwareLogTopic topic) => topic switch
    {
        SoftwareLogTopic.All => true,
        SoftwareLogTopic.RcsFaults => HasAny(entry, rcs) && HasAny(entry, rcsFaults),
        SoftwareLogTopic.CameraDrops => HasAny(entry, cameras) && HasAny(entry, cameraDrops),
        _ => false
    };

    static bool HasAny(SoftwareLogEntry entry, string[] terms) =>
        terms.Any(term => entry.Source.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            entry.Text.Contains(term, StringComparison.OrdinalIgnoreCase));

    static bool SameLevel(string left, string right) =>
        CanonicalLevel(left).Equals(CanonicalLevel(right), StringComparison.OrdinalIgnoreCase);

    static string CanonicalLevel(string level) => level switch
    {
        "错误" or "error" => "Error",
        "警告" or "warning" => "Warning",
        "信息" or "info" => "Info",
        _ => level
    };
}
