using System.Collections.ObjectModel;
using System.ComponentModel;
using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.ParcelFlow.Desktop;

public sealed record ParameterIssue(string Category, string Path, string Message, string? Rule = null)
{
    internal string? DisplayMessage { get; init; }
}
// An editor over the existing complete draft, never a separately persisted configuration.
public sealed class ParameterEditorModel(ConfigurationPolicyDraft policy, string applicationId,
    CapabilityDraft[] readers, CapabilityDraft[] components, Func<BarcodeFilterPolicy, string[], Task<BarcodeFilterResult>> preview, string stationId = "", ParcelConfigurationLocations? locations = null,
    CapabilityRoleDraft? operatorLoginRole = null, CapabilityRoleDraft[]? componentRoles = null)
{
    public ConfigurationPolicyDraft Policy { get; } = policy;
    public string ApplicationId { get; } = applicationId;
    public string StationId { get; } = stationId;
    public bool HasValidStationCode => Policy.StationCode.Length <= 256 && !Policy.StationCode.Any(char.IsControl) && !string.IsNullOrWhiteSpace(Policy.StationCode);
    public ParcelConfigurationLocations? Locations { get; } = locations;
    internal Func<ParcelConfiguration>? BuildStartupCandidate { get; init; }
    internal bool EditsStationAdvanced { get; init; }

    internal void ApplyStationTemplate(ParcelConfiguration current, StationTemplate template, SmParameterAudience audience)
    {
        var candidate = StationTemplateCodec.ApplyToDraft(current, template, audience);
        var source = ConfigurationPolicyDraft.From(candidate);
        Policy.WorkstationPage = source.WorkstationPage;
        Policy.ReadTimeoutMs = source.ReadTimeoutMs;
        Policy.BarcodePattern = source.BarcodePattern;
        Policy.BarcodeExclusionPattern = source.BarcodeExclusionPattern;
        Policy.RejectMultipleCodes = source.RejectMultipleCodes;
        Policy.MultiCodeSeparator = source.MultiCodeSeparator;
        Policy.HistoryDays = source.HistoryDays;
        Policy.DiagnosticLogDays = source.DiagnosticLogDays;
        Policy.AutomaticHistoryCleanup = source.AutomaticHistoryCleanup;
        Policy.CleanupHour = source.CleanupHour;
        if (audience != SmParameterAudience.Field)
        {
            foreach (var field in Readers.SelectMany(reader => reader.Parameters))
                if (template.CameraSharedParameters.TryGetValue(field.Field.Key, out var value)) field.Value = value;
            if (candidate.Wcs is { } rcs)
                foreach (var field in Components.Where(component => component.InstanceId == rcs.InstanceId).SelectMany(component => component.Parameters))
                    if (template.RcsSharedParameters.TryGetValue(field.Field.Key, out var value)) field.Value = value;
        }
        ValidateFields();
    }
    public SmDisplayPreferenceDraft? DisplayPreferences { get; set; }
    public BusinessDesktopProfile DesktopProfile => BusinessDesktopCatalog.For(ApplicationId);
    public CapabilityDraft[] Readers { get; } = readers.Select(r => { if (BusinessDesktopCatalog.For(applicationId).UsesStationCameraConfiguration) r.UseSimpleCameraConfiguration(); return r; }).ToArray();
    public CapabilityDraft[] Components { get; } = components.Select(c => { if (BusinessDesktopCatalog.For(applicationId).UsesRcsOnlyConfiguration) c.UseRcsOnly(); return c; }).ToArray();
    // Daily schema-3 roles and startup bindings already own their respective candidate.
    // This is a read-only projection; never copy role state into the component inventory.
    public CapabilityRoleDraft? OperatorLoginRole { get; } = operatorLoginRole;
    public bool HasOperatorLogin => OperatorLoginRole is { } role ? role.Selection.Capability is not null
        : Components.Any(c => c.Role == "operator-login" && c.Bound);
    public IReadOnlyList<CapabilityRoleDraft> ComponentRoles { get; } = componentRoles ?? [];
    // Display existing role ownership without changing the inventory or bindings.
    public string ComponentLabel(CapabilityDraft component)
    {
        var roles = ComponentRoles.Where(r => ReferenceEquals(r.Selection.Capability, component)).Select(r => r.Role switch
        { "登录" => "操作员登录", "默认秤" => "默认称重", _ => r.Role }).ToArray();
        return roles.Length > 0 ? string.Join(" / ", roles) : component.Role switch
        { "operator-login" => "操作员登录", "default-scale" => "默认称重", _ => (component.Kind == "login" ? "操作员登录（未绑定）" : ChineseInterfaceText.CapabilityKind(component.Kind)) + (Components.Count(x => x.Kind == component.Kind) > 1 ? "（" + (Array.IndexOf(Components, component) + 1) + "）" : "") };
    }
    public string ComponentName(CapabilityDraft component)
    {
        var name = ParameterOwnership.IsRcs(component) ? "RCS 服务" : component.Provider?.Implementation switch
        {
            "reference-integration" => "RCS 服务",
            "reference-login" => "本机模拟认证",
            "reference-weight" => "模拟称重",
            _ => ChineseInterfaceText.CapabilityKind(component.Kind)
        };
        var peers = Components.Where(c => c.Kind == component.Kind).ToArray();
        return peers.Length > 1 ? name + "（" + (Array.IndexOf(peers, component) + 1) + "）" : name;
    }
    public ObservableCollection<ParameterIssue> Issues { get; } = [];
    public Func<BarcodeFilterPolicy, string[], Task<BarcodeFilterResult>> Preview { get; } = preview;
    public Func<string, string, Task<string>>? CameraSerialReader { get; set; }
    public Func<string, Task<DiscoveredCamera[]>>? CameraDiscoverer { get; set; }
    readonly Dictionary<CapabilityDraft, (string Ip, string Serial, string Engine)> discovered = [];
    internal static string CameraField(CapabilityDraft reader, string key) =>
        reader.Parameters.FirstOrDefault(field => field.Field.Key == key)?.Value ?? "";
    internal void BindDiscoveredCamera(CapabilityDraft reader, DiscoveredCamera camera, string engine)
    {
        if (!Readers.Contains(reader) || !reader.IsSimpleCamera || CameraField(reader, "reader.engine") != engine)
            throw new InvalidOperationException("所选识码方式与本位不同，请按本位识码方式重新扫描。");
        if (camera.HasIpConflict || string.IsNullOrWhiteSpace(camera.Serial) || camera.Serial.Length > 32 || camera.Serial.Any(char.IsControl))
            throw new InvalidOperationException("此相机的地址或序列号无法确认，请核对后重新扫描。");
        if (OtherCameraOwns(reader, camera))
            throw new InvalidOperationException("另一侧已使用此相机。请先清空另一侧的 IP，再设为本位相机。");
        reader.Parameters.Single(field => field.Field.Key == "device.ip").Value = camera.Ip;
        reader.Parameters.Single(field => field.Field.Key == "device.serial").Value = camera.Serial;
        discovered[reader] = (camera.Ip, camera.Serial, engine);
    }
    internal bool OtherCameraOwns(CapabilityDraft reader, DiscoveredCamera camera) =>
        Readers.Any(other => other != reader && (CameraField(other, "device.ip") == camera.Ip ||
            CameraField(other, "device.serial") == camera.Serial));

    public Task ReadCameraIdentityAsync(CapabilityDraft reader) => ReadCameraIdentityAsync(reader, null);

    async Task ReadCameraIdentityAsync(CapabilityDraft reader, string? expectedSerial)
    {
        if (!Readers.Contains(reader) || !reader.IsSimpleCamera) throw new InvalidOperationException("请选择本页的内置相机。");
        var ip = reader.Parameters.Single(p => p.Field.Key == "device.ip").Value;
        var engine = reader.Parameters.Single(p => p.Field.Key == "reader.engine").Value;
        var serial = reader.Parameters.Single(p => p.Field.Key == "device.serial");
        var originalSerial = serial.Value; var provider = reader.Provider;
        var read = CameraSerialReader ?? throw new InvalidOperationException("当前窗口不能读取相机身份，请重新打开设置。");
        var value = await read(ip, engine);
        if (!reader.Parameters.Contains(serial) || reader.Provider != provider || reader.Parameters.Single(p => p.Field.Key == "device.ip").Value != ip ||
            reader.Parameters.Single(p => p.Field.Key == "reader.engine").Value != engine || serial.Value != originalSerial)
            throw new InvalidOperationException("读取期间相机设置已改变，本次结果未采用；请重新保存。");
        if (expectedSerial is not null && value != expectedSerial)
            throw new InvalidOperationException("该 IP 的相机已更换。请重新扫描并核对序列号。");
        serial.Value = value;
        if (expectedSerial is null) discovered.Remove(reader);
    }
    public async Task<bool> PrepareCameraIdentitiesAsync()
    {
        foreach (var reader in Readers.Where(reader => reader.IsSimpleCamera && !reader.ConfigureLater))
        {
            var serial = CameraField(reader, "device.serial");
            var selected = discovered.TryGetValue(reader, out var camera) &&
                camera == (CameraField(reader, "device.ip"), serial, CameraField(reader, "reader.engine"));
            if (!selected && !string.IsNullOrWhiteSpace(serial)) continue;
            try { await ReadCameraIdentityAsync(reader, selected ? camera.Serial : null); }
            catch (Exception error)
            {
                ReportField("驱动", reader.InstanceId + "/device.ip", ChineseInterfaceText.ParameterMessage(error.Message,
                    "无法读取相机序列号，请检查 IP、网络和相机供电后重新保存。"));
                return false;
            }
        }
        return true;
    }
    public event EventHandler? ValidationChanged;
    public void ClearIssues()
    {
        if (Issues.Count == 0) return;
        Issues.Clear();
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }
    static string WeightRangeField(string message) => message.Contains("WeightRange.MinimumWeight", StringComparison.Ordinal) ? "MinimumWeight" : "MaximumWeight";
    public void ReportBackendFailure(string layer, string reason)
    {
        var detail = layer + " " + reason;
        bool Mentions(string key) => detail.Contains(key, StringComparison.OrdinalIgnoreCase);
        if (Mentions("StationCode") || Mentions("station code") || Mentions("供包台编号"))
        {
            ReportField("系统", nameof(Policy.StationCode), reason,
                UiText.Get(string.IsNullOrWhiteSpace(Policy.StationCode) ? "Settings.StationCodeRequired" : "Settings.StationCodeInvalid"));
            return;
        }
        var rcs = Components.FirstOrDefault(ParameterOwnership.IsRcs);
        if (rcs is not null)
        {
            var cameraCode = Mentions("left-bcr-code") ? "left-bcr-code" : Mentions("right-bcr-code") ? "right-bcr-code" : null;
            if (cameraCode is not null)
            {
                var label = UiText.Get(cameraCode == "left-bcr-code" ? "Param.CameraLeftCode" : "Param.CameraRightCode");
                ReportField("驱动", rcs.InstanceId + "/" + cameraCode, reason, UiText.Format("Settings.CameraCodeInvalid", label));
                return;
            }
            if (Mentions("/rcs/sorter/api") || Mentions("RCS 服务地址") ||
                Mentions("target") && (Mentions(rcs.InstanceId) || Mentions("RCS") || Mentions("Wcs") ||
                    reason.TrimStart().StartsWith("Target", StringComparison.OrdinalIgnoreCase) || layer.Equals("Target", StringComparison.OrdinalIgnoreCase)))
            {
                ReportField("组件", rcs.InstanceId + "/Target", reason, UiText.Get("Settings.RcsTargetInvalid"));
                return;
            }
        }
        var cameraKey = Mentions("device.serial") ? "device.serial" : Mentions("device.ip") ? "device.ip" : null;
        if (cameraKey is not null)
        {
            var candidates = Readers.Where(r => r.Parameters.Any(p => p.Field.Key == cameraKey)).ToArray();
            var matches = candidates.Where(r => Mentions(r.InstanceId) ||
                (r.Role == "left" && Mentions("左相机")) || (r.Role == "right" && Mentions("右相机"))).ToArray();
            var reasonText = UiText.Get(cameraKey == "device.ip" ? "Settings.CameraIpInvalid" : "Settings.CameraSerialInvalid");
            if (matches.Length == 0 && candidates.Length == 1) matches = candidates;
            if (matches.Length == 1) ReportField("驱动", matches[0].InstanceId + "/" + cameraKey, reason, reasonText);
            else ReportField("驱动", "", reason, reasonText);
            return;
        }
        Report(reason);
    }

    public void Report(string message)
    {
        if (message.Contains("BarcodeFilter.MultiCodeSeparator", StringComparison.Ordinal)) Issues.Add(new("业务模块", "MultiCodeSeparator", message));
        else if (message.Contains("BarcodeFilter.ExclusionPattern", StringComparison.Ordinal)) Issues.Add(new("业务模块", "BarcodeExclusionPattern", message));
        else if (message.Contains("BarcodeFilter.Pattern", StringComparison.Ordinal)) Issues.Add(new("业务模块", "BarcodePattern", message));
        else if (message.Contains("DiagnosticLogDays", StringComparison.Ordinal)) Issues.Add(new("系统", "DiagnosticLogDays", message));
        else if (message.Contains("HistoryDays", StringComparison.Ordinal)) Issues.Add(new("系统", "HistoryDays", message));
        else if (message.Contains("WeightRange", StringComparison.Ordinal)) Issues.Add(new("业务模块", WeightRangeField(message), message));
        else if (message.Contains("StationCode", StringComparison.Ordinal) || message.Contains("station code", StringComparison.OrdinalIgnoreCase)) Issues.Add(new("系统", "StationCode", message));
        else
        {
            var matching = Readers.Concat(Components).SelectMany(d => d.Parameters.Select(p => (Draft: d, Field: p.Field))).Where(x => message.Contains(x.Field.Key, StringComparison.Ordinal)).ToArray();
            var specific = matching.Where(x => message.StartsWith(x.Draft.Role + " · ", StringComparison.Ordinal) ||
                message.StartsWith(x.Draft.InstanceId + ":", StringComparison.Ordinal) || message.StartsWith(x.Draft.InstanceId + "/", StringComparison.Ordinal)).ToArray();
            if (specific.Length > 0) matching = specific;
            // An unqualified shared field name cannot identify the left or right
            // instance. Keep it in full-candidate diagnostics rather than falsely
            // attaching the same failure to every camera.
            if (matching.Length != 1) Issues.Add(new("全部设置", "", message));
            else foreach (var item in matching) Issues.Add(new(ParameterOwnership.CategoryName(ParameterOwnership.Category(item.Draft, item.Field.Key)), item.Draft.InstanceId + "/" + item.Field.Key, message));
        }
        Deduplicate();
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }
    internal long FullValidationRevision { get; private set; }
    public bool ValidateFields(int? category = null, IReadOnlySet<string>? paths = null)
    {
        if (category is null && paths is null) FullValidationRevision++;
        Issues.Clear();
        void Issue(string category, string key, string message, string? displayMessage = null) => Issues.Add(new(category, key, message) { DisplayMessage = displayMessage });
        void Number(string name, string value, int min, int max)
        {
            var label = UiText.Get(name switch
            {
                "QueueCapacity" => "DraftError.Queue", "TimeoutMs" => "DraftError.Timeout",
                "MaximumOperations" => "DraftError.Maximum", "ResidentHistory" => "DraftError.Resident",
                "ReadTimeoutMs" => "DraftError.ReadTimeout", "SessionLifetimeMs" => "DraftError.Lifetime",
                "DiagnosticLogDays" => "DraftError.LogDays", "HistoryDays" => "DraftError.History",
                "CleanupHour" => "DraftError.Hour", _ => "DraftError.Number"
            });
            try { _ = ConfigurationPolicyDraft.Integer(value, label, min, max); }
            catch (InvalidOperationException ex)
            {
                Issue(name is "ReadTimeoutMs" or "QueueCapacity" or "TimeoutMs" or "MaximumOperations" or "SessionLifetimeMs" ? "业务模块" : "系统", name, ex.Message, ex.Message);
            }
        }
        if (BusinessDesktopCatalog.For(ApplicationId).UsesLegacyWeightAndQueueFields) { Number(nameof(Policy.QueueCapacity), Policy.QueueCapacity, 1, 4096); Number(nameof(Policy.TimeoutMs), Policy.TimeoutMs, 100, 30000); }
        if (BusinessDesktopCatalog.For(ApplicationId).UsesLegacyWeightAndQueueFields) Number(nameof(Policy.MaximumOperations), Policy.MaximumOperations, 1, 100000);
        Number(nameof(Policy.ResidentHistory), Policy.ResidentHistory, 1, 10000);
        if (Policy.WorkstationPage is { } page && !WorkstationPages.IsAllowed(ApplicationId, page))
            Issue("业务模块", nameof(Policy.WorkstationPage), UiText.Format("Page.Invalid", page));
        if (BusinessDesktopCatalog.For(ApplicationId).UsesScanAndBarcodePolicy) Number(nameof(Policy.ReadTimeoutMs), Policy.ReadTimeoutMs, SystemParameterDefaults.MinimumReadTimeoutMs, SystemParameterDefaults.MaximumReadTimeoutMs);
        if (BusinessDesktopCatalog.For(ApplicationId).UsesStationDisplayPreferences && DisplayPreferences?.Validate() is { } preferenceError)
            Issue("系统", Enum.IsDefined(DisplayPreferences.OpeningMode) ? "CueVolume" : "WindowOpeningMode", preferenceError);
        if (BusinessDesktopCatalog.For(ApplicationId).UsesLegacyWeightAndQueueFields && HasOperatorLogin) Number(nameof(Policy.SessionLifetimeMs), Policy.SessionLifetimeMs, 100, 86400000);
        if (Policy.DiagnosticLogDays.Length > 0) Number(nameof(Policy.DiagnosticLogDays), Policy.DiagnosticLogDays, 1, 3650);
        if (Policy.HistoryDays.Length > 0) Number(nameof(Policy.HistoryDays), Policy.HistoryDays, 7, 30);
        if (BusinessDesktopCatalog.For(ApplicationId).UsesScanAndBarcodePolicy)
        {
            Number(nameof(Policy.CleanupHour), Policy.CleanupHour, 0, 23);
            if (Policy.AutomaticHistoryCleanup && Policy.HistoryDays.Length == 0) Issue("系统", "HistoryDays", UiText.Get("DraftError.Retention"));
            try { _ = TimeZoneInfo.FindSystemTimeZoneById(Policy.CleanupTimeZoneId); }
            catch (Exception error) when (error is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException) { Issue("系统", "CleanupTimeZoneId", UiText.Get("DraftError.TimeZone")); }
        }
        if (BusinessDesktopCatalog.For(ApplicationId).UsesLegacyWeightAndQueueFields && Policy.WeightRangeEnabled)
            try { _ = Policy.BuildWeightRange(); } catch (InvalidOperationException ex) { Issue("业务模块", ex is ConfigurationPolicyDraft.WeightLimitException limit ? limit.Field : "MaximumWeight", ex.Message); }
        if (!decimal.TryParse(Policy.MinimumFreeMiB, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var reserve) || reserve < 1 || reserve > 1048576)
            Issue("系统", nameof(Policy.MinimumFreeMiB), UiText.Get("DraftError.FreeSpace"));
        if (!HasValidStationCode)
        {
            var reason = UiText.Get(string.IsNullOrWhiteSpace(Policy.StationCode) ? "Settings.StationCodeRequired" : "Settings.StationCodeInvalid");
            Issue("系统", nameof(Policy.StationCode), reason, reason);
        }
        foreach (var draft in Readers.Concat(Components.Where(x => x.Bound || x.Enabled)))
        {
            var fieldCategory = ParameterOwnership.CategoryName(ParameterOwnership.ObjectCategory(draft));
            if (draft.ProviderChangePending) Issue(fieldCategory, draft.InstanceId + "/Provider", "请确认切换并重置参数，或取消切换；当前输入保留。");
            if (draft.Provider is null) { Issue(fieldCategory, draft.InstanceId, draft.ProviderIdentity); continue; }
            // An untouched absent optional value stays omitted. Clearing a displayed
            // typed default is an invalid edit, not an invisible fallback.
            var values = draft.Parameters.Where(p => p.Value.Length > 0 || p.Field.Default is not null &&
                p.Field.Type is "integer" or "boolean" or "choice" or "string-list").ToDictionary(p => p.Field.Key, p => p.Value);
            var isRcs = ParameterOwnership.IsRcs(draft);
            if (isRcs)
            {
                try { _ = RcsRequestPolicy.SpecifiedChuteCode(values); }
                catch (System.IO.InvalidDataException error)
                {
                    var key = values.GetValueOrDefault(RcsRequestPolicy.DestinationMode) == "true" ? RcsRequestPolicy.DestinationChuteCode : RcsRequestPolicy.DestinationMode;
                    Issue(fieldCategory, draft.InstanceId + "/" + key, error.Message);
                }
            }
            var schema = draft.Provider.Parameters;
            if (draft.ConfigureLater)
            {
                if (!EditsStationAdvanced) continue;
                var advanced = isRcs ? SmParameterOwnership.StationRcsAdvancedKeys :
                    draft.IsSimpleCamera ? SmParameterOwnership.StationCameraAdvancedKeys : null;
                if (advanced is null) continue;
                // A deferred endpoint can omit its connection details, but the station still edits these values.
                schema = schema.Where(field => advanced.Contains(field.Key)).ToArray();
                values = values.Where(value => advanced.Contains(value.Key)).ToDictionary();
            }
            foreach (var error in ExtensionSchema.Validate(schema, values))
            {
                var key = error.Split(':')[0];
                if (isRcs && key is RcsRequestPolicy.DestinationChuteCode or RcsRequestPolicy.DestinationMode) continue;
                Issue(ParameterOwnership.CategoryName(ParameterOwnership.Category(draft, key)), draft.InstanceId + "/" + key, draft.Role + " · " + error);
            }
            if (draft.ConfigureLater) continue;
            // The editor checks address syntax. Saving the configuration also checks device identity.
            if (draft.Provider.Implementation is "extension:hikrobot.idmvs-reader/idmvs-reader" or "extension:hikrobot.mvs-acquisition/mvs-acquisition" or "hikrobot-mvs" or "hikrobot-idmvs" or "hikrobot-mvs-reader" or "tcp-line" && values.TryGetValue("device.ip", out var ip))
            {
                if (!System.Net.IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() != ip)
                    Issues.Add(new("驱动", draft.InstanceId + "/device.ip", "请填写完整的 IPv4 地址，使用四段 0～255 的数字。", "ipv4-format"));
                else if (ip is "0.0.0.0" or "255.255.255.255")
                    Issues.Add(new("驱动", draft.InstanceId + "/device.ip", "此地址不能用于相机连接，请填写具体相机地址。", "ipv4-address"));
            }
            if (isRcs)
            {
                if (!Uri.TryCreate(draft.Target, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https") ||
                    endpoint.AbsolutePath != "/rcs/sorter/api" || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.UserInfo.Length != 0)
                {
                    var reason = UiText.Get("Settings.RcsTargetInvalid");
                    Issue("组件", draft.InstanceId + "/Target", reason, reason);
                }
            }
        }
        foreach (var (key, message) in new[]
        {
            ("device.ip", "左右相机的 IP 地址重复，请分别填写两台相机的实际 IP 地址。"),
            ("device.serial", "左右相机对应同一序列号，请检查 IP 和实际连接的设备。")
        })
        {
            var cameraValues = Readers.Where(r => r.IsSimpleCamera && !r.ConfigureLater)
                .Select(r => (Reader: r, Value: r.Parameters.FirstOrDefault(p => p.Field.Key == key)?.Value));
            foreach (var duplicate in cameraValues.Where(x => !string.IsNullOrWhiteSpace(x.Value))
                .GroupBy(x => x.Value, StringComparer.Ordinal).Where(g => g.Count() > 1).SelectMany(g => g))
                Issue("驱动", duplicate.Reader.InstanceId + "/" + key, message);
        }
        foreach (var rcs in Components.Where(c => c.Bound && !c.ConfigureLater && ParameterOwnership.IsRcs(c)))
        {
            var codes = Readers.Where(r => !r.ConfigureLater).Select(r =>
                (Path: rcs.InstanceId + "/" + r.Role + "-bcr-code", Code: rcs.Parameters.SingleOrDefault(p => p.Field.Key == r.Role + "-bcr-code")?.Value)).ToArray();
            foreach (var duplicate in codes.Where(c => !string.IsNullOrWhiteSpace(c.Code)).GroupBy(c => c.Code, StringComparer.Ordinal).Where(g => g.Count() > 1).SelectMany(g => g))
                Issue("驱动", duplicate.Path, "左右相机编码不能重复；取格口与心跳共用各自的编码。");
        }
        if (category is not null)
            foreach (var issue in Issues.Where(i => i.Category != ParameterOwnership.CategoryName(category.Value)).ToArray()) Issues.Remove(issue);
        if (paths is not null)
            foreach (var issue in Issues.Where(i => !paths.Contains(i.Path)).ToArray()) Issues.Remove(issue);
        Deduplicate();
        ValidationChanged?.Invoke(this, EventArgs.Empty); return Issues.Count == 0;
    }
    public async Task<bool> ValidatePageAsync(IReadOnlySet<string> paths)
    {
        var valid = ValidateFields(paths: paths);
        if (!paths.Contains("BarcodePattern") && !paths.Contains("BarcodeExclusionPattern") && !paths.Contains("RejectMultipleCodes") && !paths.Contains("MultiCodeSeparator")) return valid;
        var policy = Policy.BuildBarcodePolicy();
        var result = await Task.Run(() => Preview(policy, ["__format_check__"]));
        if (policy != Policy.BuildBarcodePolicy()) return false;
        if (result.Outcome is "InvalidPattern" or "FilterTimeout") { Report(result.Detail); return false; }
        return valid;
    }
    public void ReportField(string category, string path, string message, string? displayMessage = null)
    {
        Issues.Add(new(category, path, message) { DisplayMessage = displayMessage }); Deduplicate(); ValidationChanged?.Invoke(this, EventArgs.Empty);
    }
    void Deduplicate()
    {
        var identities = new HashSet<(string Category, string Path, string Rule)>();
        foreach (var issue in Issues.ToArray())
        {
            var rule = issue.Rule ?? (issue.Message.EndsWith(": required", StringComparison.Ordinal) ? "required" :
                issue.Message.Contains(": invalid value", StringComparison.Ordinal) ? "schema-value" : issue.Message);
            if (!identities.Add((issue.Category, issue.Path, rule))) Issues.Remove(issue);
        }
    }
}
