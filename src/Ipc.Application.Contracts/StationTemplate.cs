using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Ipc.Platform;

namespace Ipc.Application.Contracts;

public sealed record StationTemplate(int SchemaVersion, string ApplicationId, string? WorkstationPage, int? ReadTimeoutMs,
    BarcodeFilterPolicy? BarcodeFilter, StationTemplateRetention? Retention, StationTemplateOperations? OperationsPolicy,
    Dictionary<string, string> RcsSharedParameters, Dictionary<string, string> CameraSharedParameters);

public sealed record StationTemplateRetention(int? HistoryDays, int? DiagnosticLogDays);
public sealed record StationTemplateOperations(bool AutomaticHistoryCleanup, int CleanupHour, int MaximumBackupSets);

public static class StationTemplateCodec
{
    public const int MaximumBytes = 64 * 1024;
    const int Version = 1;
    static readonly JsonSerializerOptions Format = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 12,
        WriteIndented = true
    };

    static readonly Dictionary<string, (int Minimum, int Maximum)> RcsKeys = new(StringComparer.Ordinal)
    {
        ["heartbeat-interval-ms"] = (RcsRequestPolicy.MinimumHeartbeatMs, RcsRequestPolicy.MaximumHeartbeatMs),
        ["request-timeout-ms"] = (RcsRequestPolicy.MinimumTimeoutMs, RcsRequestPolicy.MaximumTimeoutMs)
    };
    static readonly Dictionary<string, (int Minimum, int Maximum)> CameraKeys = new(StringComparer.Ordinal)
    {
        ["motion.still-ms"] = (0, 2000),
        ["presence.empty-ms"] = (150, 2000)
    };

    public static byte[] Export(ParcelConfiguration effective)
    {
        var rcs = effective.Wcs is { Contract: RcsRequestPolicy.Contract } binding ? RcsRequestPolicy.NormalizeHeartbeat(binding).Parameters : null;
        var readers = ParcelBindings.Readers(effective);
        var template = new StationTemplate(Version, effective.ApplicationId, effective.WorkstationPage, effective.ReadTimeoutMs,
            effective.BarcodeFilter,
            effective.Retention is { } retention ? new(retention.HistoryDays, retention.DiagnosticLogDays) : null,
            effective.OperationsPolicy is { } policy ? new(policy.AutomaticHistoryCleanup, policy.CleanupHour, policy.MaximumBackupSets) : null,
            RcsKeys.Keys.Where(key => rcs?.ContainsKey(key) == true).ToDictionary(key => key, key => rcs![key], StringComparer.Ordinal),
            CameraKeys.Keys.Where(key => readers[0].Parameters?.GetValueOrDefault(key) is { } value &&
                readers.All(reader => reader.Parameters?.GetValueOrDefault(key) == value))
                .ToDictionary(key => key, key => readers[0].Parameters![key], StringComparer.Ordinal));
        Validate(template);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(template, Format);
        RequireSize(bytes.Length);
        return bytes;
    }

    public static StationTemplate Decode(ReadOnlySpan<byte> bytes)
    {
        RequireSize(bytes.Length);
        if (bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
        try
        {
            var template = JsonSerializer.Deserialize<StationTemplate>(bytes, Format) ?? throw new InvalidDataException("Station template is empty.");
            Validate(template);
            return template;
        }
        catch (JsonException error) { throw new InvalidDataException("Station template has an invalid or unexpected field.", error); }
    }

    public static ParcelConfiguration ApplyToDraft(ParcelConfiguration current, StationTemplate template, SmParameterAudience audience)
    {
        Validate(template);
        if (template.ApplicationId != current.ApplicationId || !Enum.IsDefined(audience))
            throw new InvalidDataException("Station template belongs to another application or editor.");
        DeviceBinding Reader(DeviceBinding original) => template.CameraSharedParameters.Count == 0 ? original
            : original with { Parameters = Merge(original.Parameters, template.CameraSharedParameters) };
        CapabilityBinding? Rcs(CapabilityBinding? original)
        {
            if (template.RcsSharedParameters.Count == 0 || original is not { Contract: RcsRequestPolicy.Contract }) return original;
            var normalized = template.RcsSharedParameters.ContainsKey("heartbeat-interval-ms") ? RcsRequestPolicy.NormalizeHeartbeat(original) : original;
            var result = normalized with { Parameters = Merge(normalized.Parameters, template.RcsSharedParameters) };
            _ = RcsRequestPolicy.ReadSettings(result);
            return result;
        }

        var merged = current with
        {
            WorkstationPage = template.WorkstationPage,
            ReadTimeoutMs = template.ReadTimeoutMs,
            BarcodeFilter = template.BarcodeFilter,
            Retention = template.Retention is { } retention ? (current.Retention ?? new()) with
            { HistoryDays = retention.HistoryDays, DiagnosticLogDays = retention.DiagnosticLogDays } : current.Retention,
            OperationsPolicy = template.OperationsPolicy is { } policy ? (current.OperationsPolicy ?? StationShiftSchedule.Default) with
            { AutomaticHistoryCleanup = policy.AutomaticHistoryCleanup, CleanupHour = policy.CleanupHour, MaximumBackupSets = policy.MaximumBackupSets } : current.OperationsPolicy,
            Wcs = Rcs(current.Wcs),
            Reader = Reader(current.Reader),
            Topology = current.Topology is { } topology ? topology with { Readers = topology.Readers.Select(Reader).ToArray() } : null,
            CapabilityInstances = current.CapabilityInstances?.Select(binding =>
                binding.InstanceId == current.Wcs?.InstanceId ? Rcs(binding)! : binding).ToArray()
        };
        var candidate = SmParameterOwnership.ProjectCandidate(current, merged, audience);
        if (candidate.OperationsPolicy is { AutomaticHistoryCleanup: true } && candidate.Retention?.HistoryDays is not (>= 7 and <= 30))
            throw new InvalidDataException("Station template enables cleanup without a valid history retention period.");
        return candidate;
    }

    static Dictionary<string, string> Merge(Dictionary<string, string>? before, Dictionary<string, string> selected)
    {
        var merged = new Dictionary<string, string>(before ?? [], StringComparer.Ordinal);
        foreach (var (key, value) in selected) merged[key] = value;
        return merged;
    }

    static void RequireSize(int length)
    {
        if (length is <= 0 or > MaximumBytes) throw new InvalidDataException("Station template exceeds its 64 KiB limit or is empty.");
    }

    static void Validate(StationTemplate template)
    {
        if (template.SchemaVersion != Version || ProductDeploymentCatalog.Find(template.ApplicationId)?.SupportsStationParameterTemplates != true ||
            template.WorkstationPage is { } page && !WorkstationPages.IsAllowed(template.ApplicationId, page) ||
            template.ReadTimeoutMs is < SystemParameterDefaults.MinimumReadTimeoutMs or > SystemParameterDefaults.MaximumReadTimeoutMs ||
            template.Retention is { HistoryDays: < 7 or > 30 } or { DiagnosticLogDays: < 1 or > 3650 } ||
            template.OperationsPolicy is { CleanupHour: < 0 or > 23 } or { MaximumBackupSets: < 1 or > 100 })
            throw new InvalidDataException("Station template has an unsupported version or setting.");
        ValidateParameters(template.RcsSharedParameters, RcsKeys);
        ValidateParameters(template.CameraSharedParameters, CameraKeys);
        if (template.BarcodeFilter is not { } filter) return;
        if (filter.Pattern is null || filter.MultiCodeSeparator is { } separator &&
            (separator.Length > 16 || separator.Any(char.IsControl) || filter.RejectMultipleCodes == false && string.IsNullOrWhiteSpace(separator)))
            throw new InvalidDataException("Station template has an invalid barcode rule.");
        try
        {
            foreach (var pattern in new[] { filter.Pattern, filter.ExclusionPattern }.OfType<string>())
            {
                if (pattern.Length > 2048 || pattern == filter.ExclusionPattern && string.IsNullOrWhiteSpace(pattern))
                    throw new ArgumentException("Invalid barcode pattern length.");
                if (!string.IsNullOrWhiteSpace(pattern))
                    _ = new Regex(@"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(25));
            }
        }
        catch (ArgumentException error) { throw new InvalidDataException("Station template has an invalid barcode rule.", error); }
    }

    static void ValidateParameters(Dictionary<string, string>? values, Dictionary<string, (int Minimum, int Maximum)> allowed)
    {
        if (values is null || values.Any(pair => !allowed.TryGetValue(pair.Key, out var limit) ||
            !int.TryParse(pair.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number < limit.Minimum || number > limit.Maximum))
            throw new InvalidDataException("Station template has an unsupported parameter or value.");
    }
}
