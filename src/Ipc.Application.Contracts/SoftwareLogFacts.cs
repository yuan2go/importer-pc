using System.Text.Json;
namespace Ipc.Application.Contracts;

public static class SoftwareLogFacts
{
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
           HasValue(query.Sources, entry.Source) && HasValue(query.EventCodes, entry.EventCode) &&
           (query.Keywords.Length == 0 || HasAny(entry, query.Keywords)) &&
           (query.OperationId is null || query.OperationId == entry.OperationId) &&
           (query.AnyOf.Length == 0 || query.AnyOf.Any(match => HasValue(match.Sources, entry.Source) &&
               HasValue(match.EventCodes, entry.EventCode) && match.KeywordGroups.All(group => HasAny(entry, group)))) &&
           (!query.KeyEvents || SameLevel("Error", entry.Level) || SameLevel("Warning", entry.Level) ||
               query.KeyEventSources.Contains(entry.Source, StringComparer.OrdinalIgnoreCase));

    static bool HasValue(string[] values, string? value) =>
        values.Length == 0 || value is not null && values.Contains(value, StringComparer.OrdinalIgnoreCase);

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
