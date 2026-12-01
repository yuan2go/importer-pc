using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ipc.Platform;

public static class DiagnosticText
{
    static readonly HashSet<string> managementCredentials = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "passwordHash", "managementPassword", "managementPasswordHash", "managementGrant",
        "managementSessionSecret", "managementSessionToken"
    };
    static readonly JsonSerializerOptions readable = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    static readonly Regex passwordAssignment = new(
        """(?i)(\b(?:management[-_]?password(?:[-_]?hash)?|password(?:[-_]?hash)?|passwd)["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*(?:"|$)|'(?:\\.|[^'\\])*(?:'|$)|[^\s,;}]+)""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static string Protect(string line) => ExcludeCredential(line, 0);

    static string ExcludeCredential(string text, int depth)
    {
        // Fast path also keeps the original formatting of ordinary diagnostics.
        if (!text.Contains("password", StringComparison.OrdinalIgnoreCase) &&
            !text.Contains("passwd", StringComparison.OrdinalIgnoreCase) &&
            !text.Contains("management", StringComparison.OrdinalIgnoreCase))
            return text;
        if (depth < 8 && text.AsSpan().TrimStart() is var trimmed && !trimmed.IsEmpty && trimmed[0] is '{' or '[')
        {
            try
            {
                var node = JsonNode.Parse(text);
                if (ExcludeFields(node, depth)) return node!.ToJsonString(readable);
                return text;
            }
            catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException) { }
        }
        return passwordAssignment.Replace(text, "$1\"[管理凭据已省略]\"");
    }

    static bool ExcludeFields(JsonNode? node, int depth)
    {
        var changed = false;
        if (node is JsonObject obj)
        {
            foreach (var (key, child) in obj.ToArray())
            {
                if (managementCredentials.Contains(key))
                {
                    obj[key] = "[管理凭据已省略]";
                    changed = true;
                }
                else if (child is JsonValue value && value.TryGetValue<string>(out var text))
                {
                    var safe = ExcludeCredential(text, depth + 1);
                    if (text != safe) { obj[key] = safe; changed = true; }
                }
                else changed |= ExcludeFields(child, depth);
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                if (array[i] is JsonValue value && value.TryGetValue<string>(out var text))
                {
                    var safe = ExcludeCredential(text, depth + 1);
                    if (text != safe) { array[i] = safe; changed = true; }
                }
                else changed |= ExcludeFields(array[i], depth);
            }
        }
        return changed;
    }
}
