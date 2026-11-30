using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
namespace Ipc.Application.ParcelFlow.Desktop;

public sealed record ConfigurationChangeItem(string Category, string Object, string Label, string Before, string After, string Path, string TechnicalPath)
{
    public string Location => Category + " / " + Object;
    public override string ToString() => Label + " · " + Location;
    public string Activation { get; init; } = "重启后生效";
}

// Review reads the existing draft and revision. The submission path checks them again at save time.
public partial class ParcelViewModel
{
    string? reviewedConfigurationSignature;
    ParcelConfiguration? configurationReviewBaseline;
    ConfigurationChangeItem[] reviewedConfigurationChanges = [];
    string configurationSubmissionOutcome = "", configurationSubmissionDetail = "";
    string? configurationCheckSummary;
    internal void SetConfigurationCheckSummary(string? summary)
    {
        configurationCheckSummary = summary;
        Changed(nameof(ConfigurationFooterText));
    }
    public bool HasUnconfirmedConfigurationSubmission => unconfirmedSubmission is not null;
    public string ConfigurationSubmissionOutcome => configurationSubmissionOutcome;
    public string ConfigurationSubmissionDetail => configurationSubmissionDetail;
    public bool ConfigurationReviewIsCurrent => reviewedConfigurationSignature is not null && reviewedConfigurationSignature == CurrentReviewSignature();
    public bool HasConfigurationEdits => HasUnsavedConfiguration || HasUnsavedDisplayPreferences;
    public bool CanDiscardConfiguration => !Busy && HasConfigurationEdits && !HasUnconfirmedConfigurationSubmission &&
        smPreferences?.HasUnconfirmedWrite != true;
    public string ConfigurationFooterText
    {
        get
        {
            if (savingEditedConfiguration) return UiText.Get("Settings.SavingAndApplying");
            if (NeedsConfigurationReload) return configurationSubmissionDetail;
            if (smPreferences?.HasUnconfirmedWrite == true) return UiText.Get("Settings.SaveUnconfirmed");
            if (configurationCheckSummary is { } summary) return summary;
            if (HasConfigurationEdits)
            {
                try
                {
                    var count = GetConfigurationChangeItems().Length;
                    if (count > 0) return UiText.Format("Param.DirtyCount", count);
                }
                catch (Exception error) when (error is InvalidOperationException or JsonException or System.IO.InvalidDataException or ArgumentException)
                {
                    // Invalid raw input is still an edit, even before it can be counted as a change.
                }
                return UiText.Get("Param.Dirty");
            }
            if (Snapshot?.Configuration.Failure is not null) return ConfigurationActivationOutcome;
            if (Snapshot?.Configuration.Pending is not null) return UiText.Get("Param.AppliedAfterRestart");
            return UiText.Get(HasLoadedConfiguration ? "Param.AllApplied" : "Common.Pending");
        }
    }
    public bool NeedsConfigurationReload => !savingEditedConfiguration && !submittingConfiguration &&
        (HasUnconfirmedConfigurationSubmission || ConfigurationSubmissionOutcome == "Conflict");
    public bool CanReviewConfiguration => !Busy && !NeedsConfigurationReload && HasConfigurationEdits &&
        (IsManagementMode || !HasUnsavedConfiguration && DesktopProfile.UsesStationDisplayPreferences);
    public bool CanSubmitReviewedConfiguration => (CanConfigure || IsManagementMode && !HasUnsavedConfiguration && HasUnsavedDisplayPreferences) && ConfigurationReviewIsCurrent && reviewedConfigurationChanges.Length > 0 && !HasUnconfirmedConfigurationSubmission && (HasUnsavedConfiguration || HasUnsavedDisplayPreferences);
    public ConfigurationChangeItem[] ReviewedConfigurationChanges => reviewedConfigurationChanges;
    public string ConfigurationDraftStatusText => HasUnconfirmedConfigurationSubmission ? UiText.Get("Settings.SaveUnconfirmed") : UiText.Get(HasUnsavedConfiguration || HasUnsavedDisplayPreferences ? "Param.Dirty" : "Param.AllApplied");
    public bool HasPreferenceSaveFailure => smPreferences?.LastSaveComplete == false;
    public string ConfigurationActivationGuidance => UiText.Get(DesktopProfile.SupportsLiveConfiguration ? "Param.ApplyGuidance" : "Param.RestartGuidance");
    public string ConfigurationSavedStatusText => HasUnconfirmedConfigurationSubmission ? "请先查看上次保存结果" : Snapshot?.Configuration.Failure is not null ? ConfigurationActivationOutcome :
        Snapshot?.Configuration.Pending is not null ? "已保存 · 重启软件后生效" : configurationSubmissionOutcome == "Effective" ? "设置已保存并生效" : ConfigurationActivationGuidance;
    string CurrentReviewSignature() => configurationAuthority + "\n" + (configurationAuthority == "高级JSON" ? ConfigurationDraft : ConfigurationEditSignature()) + "\n" + WindowModeDraft + "\n" + smPreferences?.Signature;
    ParcelConfiguration CurrentReviewCandidate() => configurationAuthority switch
    {
        "高级JSON" => Wire.Decode<ParcelConfiguration>(ConfigurationDraft),
        "结构化表单" => BuildStructuredConfiguration(),
        _ => throw new InvalidOperationException("先读取当前设置；输入保留。")
    };
    public async Task<bool> PrepareConfigurationReviewAsync()
    {
        SetConfigurationCheckSummary(null);
        ParameterEditor?.ClearIssues();
        reviewedConfigurationSignature = null; NotifyConfigurationReview();
        if (HasUnconfirmedConfigurationSubmission) { Message = "上次保存结果未确认，请先查看保存结果。已填写的内容会保留。"; return false; }
        if (HasUnsavedDisplayPreferences && smPreferences?.Validate() is { } preferenceError)
        { Message = preferenceError; return false; }
        if (!HasUnsavedConfiguration && HasUnsavedDisplayPreferences && WindowPreferenceChanges().Length > 0)
        {
            reviewedConfigurationSignature = CurrentReviewSignature();
            reviewedConfigurationChanges = WindowPreferenceChanges();
            configurationSubmissionOutcome = ""; NotifyConfigurationReview(); return true;
        }
        if (configurationAuthority == "结构化表单" && ParameterEditor is { } identityEditor && !await identityEditor.PrepareCameraIdentitiesAsync())
        { Message = UiText.Get("Param.NoCameraSerial"); return false; }
        if (configurationAuthority == "结构化表单" && ParameterEditor is { } editor && !editor.ValidateFields())
        {
            validationState = "有设置需要修正";
            NotifyConfigurationEditorState();
            Message = ChineseInterfaceText.ParameterMessage(editor.Issues[0].Message, UiText.Get("Param.FixHighlighted"));
            return false;
        }
        ParcelConfiguration candidate;
        try { candidate = CurrentReviewCandidate(); }
        catch (Exception error) when (error is InvalidOperationException or JsonException or System.IO.InvalidDataException or ArgumentException)
        {
            validationState = "有设置需要修正";
            if (configurationAuthority == "结构化表单") ParameterEditor?.Report(error.Message);
            NotifyConfigurationEditorState(); Message = UiText.Get("Param.FixHighlighted"); return false;
        }
        var signature = CurrentReviewSignature();
        var validation = await ServiceAsync(() => application.ValidateConfigurationAsync(candidate));
        if (signature != CurrentReviewSignature())
        { validationState = "检查期间输入已改变"; NotifyConfigurationEditorState(); Message = UiText.Get("Param.ChangeDuringValidation"); return false; }
        validationState = validation.Status == "Validated" ? "检查通过" : ChineseInterfaceText.ParameterMessage(validation.Reason, "检查未通过，请查看诊断详情并修正设置。");
        if (validation.Status != "Validated")
        { if (configurationAuthority == "结构化表单") ParameterEditor?.ReportBackendFailure("", validation.Reason); NotifyConfigurationEditorState(); Message = validationState; return false; }
        // The same rules the Application applies; it may still fall back to a restart (e.g. an unconfirmed request).
        var live = Snapshot is { } snapshot && (ConfigurationActivation.RulesOnly(snapshot.ApplicationId, snapshot.Configuration.Effective, snapshot.Configuration.Pending, candidate) ||
            ConfigurationActivation.LiveDevices(snapshot.ApplicationId, snapshot.Configuration.Effective, snapshot.Configuration.Pending, candidate) is not null);
        reviewedConfigurationChanges = [.. BuildConfigurationChangeItems(configurationReviewBaseline ?? structuredBase ?? Wire.Decode<ParcelConfiguration>(savedCandidate), candidate)
            .Select(c => c with { Activation = live ? "保存后立即生效" : "重启后生效" }), .. WindowPreferenceChanges()];
        if (reviewedConfigurationChanges.Length == 0)
        {
            validationState = "没有配置差异";
            NotifyConfigurationEditorState(); NotifyConfigurationReview(); Message = "没有需要保存的修改。"; return false;
        }
        reviewedConfigurationSignature = signature; configurationSubmissionOutcome = "";
        NotifyConfigurationEditorState(); NotifyConfigurationReview(); Message = "检查通过，请核对修改并填写原因。"; return true;
    }
    public ConfigurationChangeItem[] GetConfigurationChangeItems()
    {
        var candidate = CurrentReviewCandidate();
        // The saved editor document uses the same normalized defaults as the draft.
        // They should not appear as operator edits when the stored configuration omitted them.
        var savedEditor = savedCandidate.Length > 0 ? Wire.Decode<ParcelConfiguration>(savedCandidate)
            : configurationReviewBaseline ?? structuredBase ?? throw new InvalidOperationException(UiText.Get("Settings.LoadFailed"));
        return [.. BuildConfigurationChangeItems(savedEditor, candidate), .. WindowPreferenceChanges()];
    }
    void NotifyConfigurationReview()
    {
        foreach (var name in new[] { nameof(ConfigurationReviewIsCurrent), nameof(CanSubmitReviewedConfiguration), nameof(ReviewedConfigurationChanges), nameof(HasUnconfirmedConfigurationSubmission), nameof(NeedsConfigurationReload), nameof(CanReviewConfiguration), nameof(ConfigurationFooterText), nameof(ConfigurationSubmissionOutcome), nameof(ConfigurationSubmissionDetail), nameof(ConfigurationDraftStatusText), nameof(ConfigurationSavedStatusText) }) Changed(name);
    }
    ConfigurationChangeItem[] BuildConfigurationChangeItems(ParcelConfiguration original, ParcelConfiguration candidate)
    {
        using var before = JsonDocument.Parse(Wire.Encode(original)); using var after = JsonDocument.Parse(Wire.Encode(candidate));
        List<ConfigurationChangeItem> changes = [];
        var drafts = ReaderDrafts.Select(x => x.Capability).Concat(CapabilityDrafts).DistinctBy(x => x.InstanceId).ToDictionary(x => x.InstanceId);
        // DeviceBinding uses DeviceId whereas the editor uses its capability instance.
        // Resolve both identities without exposing JSON property paths to operators.
        foreach (var reader in ReaderDrafts) drafts.TryAdd(reader.Original.DeviceId, reader.Capability);
        static string? Identity(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) return null;
            foreach (var key in new[] { "InstanceId", "DeviceId", "Id" }) if (value.TryGetProperty(key, out var id) && id.ValueKind == JsonValueKind.String) return id.GetString();
            return null;
        }
        static JsonElement Property(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
        static string Read(JsonElement value) => value.ValueKind switch { JsonValueKind.Undefined => "未设置", JsonValueKind.Null => "未设置", JsonValueKind.String => value.GetString() ?? "", _ => value.GetRawText() };
        void Add(JsonElement left, JsonElement right, string path, string? instance, string? parameter)
        {
            var category = "高级设置"; var owner = "全部设置"; var label = "其他配置项"; var fieldPath = ""; var showValues = false;
            var translateChoice = false; string? unit = null, defaultValue = null;
            if (instance is not null && drafts.TryGetValue(instance, out var draft))
            {
                owner = draft.Kind == "observation" ? draft.Role switch { "left" => "左相机", "right" => "右相机", _ => draft.Role } : ParameterOwnership.IsRcs(draft) ? "RCS 服务" : ParameterEditor?.ComponentLabel(draft) ?? draft.InstanceId;
                category = ParameterOwnership.CategoryName(parameter is null ? ParameterOwnership.ObjectCategory(draft) : ParameterOwnership.Category(draft, parameter));
                if (parameter is not null && draft.Parameters.FirstOrDefault(x => x.Field.Key == parameter) is { } p)
                { label = ChineseInterfaceText.ParameterName(parameter, p.EditorLabel); fieldPath = draft.InstanceId + "/" + parameter; showValues = !p.IsSensitive; translateChoice = p.Field.Type is "choice" or "boolean"; unit = p.Field.Unit; defaultValue = p.Field.Default; }
                else if (path.EndsWith(".Target", StringComparison.Ordinal)) { label = "连接目标"; fieldPath = draft.InstanceId + "/Target"; showValues = true; }
                else label = path.Split('.').Last() switch
                {
                    "Enabled" => "启用状态",
                    "Implementation" or "Driver" => "连接方式",
                    "Version" => "组件版本",
                    "Contract" => "服务协议",
                    "InstanceId" or "DeviceId" => "设备与组件标识",
                    "Package" => "组件安装来源",
                    "Module" => "组件模块",
                    _ => "其他配置项"
                };
                if (category == "系统") owner = "供包台标识";
                else if (category == "业务模块") owner = "格口请求";
                else if (parameter is "left-bcr-code" or "right-bcr-code") owner = parameter.StartsWith("left", StringComparison.Ordinal) ? "左相机" : "右相机";
            }
            else
            {
                var policy = path switch
                {
                    "StationCode" => ("系统", "供包台标识", "供包台编号", "StationCode"),
                    "WorkstationPage" => ("业务模块", UiText.Get("Page.Setting"), UiText.Get("Page.Setting"), "WorkstationPage"),
                    "ReadTimeoutMs" => ("业务模块", "条码筛选", "自动识读期限", "ReadTimeoutMs"),
                    "QueueCapacity" => ("业务模块", "接收与等待限制", "扫码消息缓冲上限", "QueueCapacity"),
                    "TimeoutMs" => ("业务模块", "接收与等待限制", "外部服务等待时间（毫秒）", "TimeoutMs"),
                    "MaximumOperations" => ("业务模块", "接收与等待限制", "待处理作业上限", "MaximumOperations"),
                    "DeferredConnections" => ("系统", "连接配置状态", "稍后配置的连接", ""),
                    "SessionLifetimeMs" => ("业务模块", "作业登录", "操作员会话时长（毫秒）", "SessionLifetimeMs"),
                    "Login" => ("业务模块", "作业登录", "操作员登录绑定", "OperatorLogin"),
                    "Retention.DiagnosticLogDays" => ("系统", "数据与记录", "日志最长保留时间", "DiagnosticLogDays"),
                    "Retention.HistoryDays" => ("系统", "数据与记录", "已结记录清理期限", "HistoryDays"),
                    "Retention.ResidentHistory" => ("系统", "数据与记录", "运行记录归档阈值", "ResidentHistory"),
                    "Retention.MinimumFreeBytes" => ("系统", "数据与记录", "磁盘预留", "MinimumFreeMiB"),
                    "BarcodeFilter.Pattern" => ("业务模块", "条码筛选", "条码筛选规则", "BarcodePattern"),
                    "BarcodeFilter" => ("业务模块", "条码筛选", "条码处理规则", "BarcodePattern"),
                    "BarcodeFilter.ExclusionPattern" => ("业务模块", "条码筛选", "条码排除规则", "BarcodeExclusionPattern"),
                    "BarcodeFilter.RejectMultipleCodes" => ("业务模块", "条码筛选", "拒绝多码", "RejectMultipleCodes"),
                    "BarcodeFilter.MultiCodeSeparator" => ("业务模块", "条码筛选", "多条码分隔符", "MultiCodeSeparator"),
                    "WeightRange.Minimum" => ("业务模块", "业务策略", "包裹重量下限", "MinimumWeight"),
                    "WeightRange.Maximum" => ("业务模块", "业务策略", "包裹重量上限", "MaximumWeight"),
                    "Weight.Source" => ("业务模块", "业务策略", "重量来源", "WeightSource"),
                    "Weight.Unit" => ("业务模块", "业务策略", "重量单位", "Unit"),
                    "Weight.Precision" => ("业务模块", "业务策略", "重量精度", "Precision"),
                    "Weight.ConfiguredValue" => ("业务模块", "业务策略", "配置重量", "ConfiguredWeight"),
                    "Weight.MaximumAgeMs" => ("业务模块", "业务策略", "测量新鲜度（ms）", "MaximumAgeMs"),
                    "Weight.WaitTimeoutMs" => ("业务模块", "业务策略", "本件等待期限（ms）", "WaitTimeoutMs"),
                    "WeightValidity" => ("业务模块", "业务策略", "重量有效性时机", "Validity"),
                    "OperationsPolicy.AutomaticHistoryCleanup" => ("系统", "数据与记录", "自动清理已结记录", "AutomaticHistoryCleanup"),
                    "OperationsPolicy.CleanupHour" => ("系统", "数据与记录", "清理时刻", "CleanupHour"),
                    "OperationsPolicy.TimeZoneId" => ("系统", "数据与记录", "清理时区", "CleanupTimeZoneId"),
                    "OperationsPolicy.MaximumBackupSets" => ("系统", "数据与记录", "清理前备份份数上限", "CleanupMaximumBackupSets"),
                    "BackupSchedule.Directory" => ("系统", "自动备份", "备份目录", "BackupDirectory"),
                    "BackupSchedule.IntervalMinutes" => ("系统", "自动备份", "备份间隔（分钟）", "BackupIntervalMinutes"),
                    "BackupSchedule.MaximumSets" => ("系统", "自动备份", "备份份数上限", "BackupMaximumSets"),
                    _ => ((string, string, string, string)?)null
                };
                if (policy is { } known) { (category, owner, label, fieldPath) = known; showValues = true; }
            }
            var oldValue = showValues ? Read(left) : left.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "未设置" : "已设置";
            var newValue = showValues ? Read(right) : right.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? "已移除" : "已更改（内容不显示）";
            if (showValues && defaultValue is not null)
            {
                if (left.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) oldValue = defaultValue;
                if (right.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) newValue = defaultValue;
            }
            unit ??= path switch
            {
                "Retention.DiagnosticLogDays" or "Retention.HistoryDays" => "天",
                "Retention.ResidentHistory" => "条",
                "BackupSchedule.IntervalMinutes" => "分钟",
                "BackupSchedule.MaximumSets" or "OperationsPolicy.MaximumBackupSets" => "份",
                "OperationsPolicy.CleanupHour" => "时",
                _ => null
            };
            if (showValues && !string.IsNullOrEmpty(unit))
            {
                if (decimal.TryParse(oldValue, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out _)) oldValue += " " + unit;
                if (decimal.TryParse(newValue, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out _)) newValue += " " + unit;
            }
            if (path == "Retention.MinimumFreeBytes")
            {
                oldValue = ((original.Retention ?? new()).MinimumFreeBytes / 1048576m).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MiB";
                newValue = ((candidate.Retention ?? new()).MinimumFreeBytes / 1048576m).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MiB";
            }
            if (path == "ReadTimeoutMs")
            {
                oldValue = original.EffectiveReadTimeoutMs + " 毫秒";
                newValue = candidate.EffectiveReadTimeoutMs + " 毫秒";
            }
            if (translateChoice)
            {
                string Choice(string value) => parameter == "no-dest-to-exp" ? value switch
                { "true" => "送往异常口（默认）", "false" => "留在原位，人工处理", "未设置" => "送往异常口（默认）", _ => value } : parameter == RcsRequestPolicy.DestinationMode ? value switch
                { "true" => "指定格口", "false" or "未设置" or "已移除" => "由 RCS 分配（默认）", _ => value } : ChineseInterfaceText.Choice(value);
                oldValue = Choice(oldValue);
                newValue = Choice(newValue);
            }
            // The JSON candidate may intentionally differ from cached form drafts.
            // Keep its exact technical path; never jump to an older form value.
            if (!CanEditStructuredConfiguration) fieldPath = "";
            changes.Add(new(category, owner, label, oldValue, newValue, fieldPath, path));
        }
        void Compare(JsonElement left, JsonElement right, string path, string? instance = null, string? parameter = null)
        {
            if (path == "DeferredConnections") { if (Read(left) != Read(right)) Add(left, right, path, null, null); return; }
            if (left.ValueKind == right.ValueKind && (left.ValueKind == JsonValueKind.Undefined || left.GetRawText() == right.GetRawText())) return;
            if (left.ValueKind == JsonValueKind.Object || right.ValueKind == JsonValueKind.Object)
            {
                instance = Identity(right) ?? Identity(left) ?? instance;
                var keys = (left.ValueKind == JsonValueKind.Object ? left.EnumerateObject().Select(x => x.Name) : []).Union(right.ValueKind == JsonValueKind.Object ? right.EnumerateObject().Select(x => x.Name) : []);
                foreach (var key in keys) Compare(Property(left, key), Property(right, key), path.Length == 0 ? key : path + "." + key, instance, path.EndsWith(".Parameters", StringComparison.Ordinal) ? key : parameter);
            }
            else if (left.ValueKind == JsonValueKind.Array && right.ValueKind == JsonValueKind.Array)
            {
                var a = left.EnumerateArray().ToArray(); var b = right.EnumerateArray().ToArray();
                var aKeys = a.Select(Identity).ToArray(); var bKeys = b.Select(Identity).ToArray();
                if (aKeys.All(x => x is not null) && bKeys.All(x => x is not null) && aKeys.Distinct().Count() == a.Length && bKeys.Distinct().Count() == b.Length)
                {
                    var aa = a.ToDictionary(x => Identity(x)!); var bb = b.ToDictionary(x => Identity(x)!);
                    foreach (var key in aa.Keys.Union(bb.Keys)) Compare(aa.GetValueOrDefault(key), bb.GetValueOrDefault(key), path + "[" + key + "]", instance);
                    if (a.Length == b.Length && aKeys.Order().SequenceEqual(bKeys.Order()) && !aKeys.SequenceEqual(bKeys)) Add(left, right, path + "（顺序）", null, null);
                }
                else for (var i = 0; i < Math.Max(a.Length, b.Length); i++) Compare(a.ElementAtOrDefault(i), b.ElementAtOrDefault(i), path + "[" + i + "]", instance);
            }
            else Add(left, right, path, instance, parameter);
        }
        if (original.Login?.InstanceId != candidate.Login?.InstanceId)
            changes.Add(new("业务模块", "作业登录", "操作员登录服务", original.Login?.InstanceId ?? "不绑定", candidate.Login?.InstanceId ?? "不绑定", CanEditStructuredConfiguration ? "OperatorLogin" : "", "Login"));
        Compare(before.RootElement, after.RootElement, "");
        return changes.DistinctBy(x => (x.Path.Length == 0 ? x.TechnicalPath : x.Path, x.Before, x.After)).ToArray();
    }
}
