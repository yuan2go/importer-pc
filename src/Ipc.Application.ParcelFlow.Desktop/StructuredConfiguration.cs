using Ipc.Presentation.Wpf;
using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Application.ParcelFlow.Desktop;

public sealed record CapabilityChoice(string Label, CapabilityDraft? Capability);
public sealed class CapabilityRoleDraft(string role, string kind, CapabilityChoice[] choices, CapabilityChoice selected, bool visible = true) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    CapabilityChoice selection = selected;
    public string Role { get; } = role;
    public string Kind { get; } = kind;
    public System.Windows.Visibility Visibility => visible ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public CapabilityChoice[] Choices { get; } = choices;
    public CapabilityChoice Selection { get => selection; set { selection = value; PropertyChanged?.Invoke(this, new(nameof(Selection))); } }
}
public sealed class PositionConfigurationDraft(DeliveryPosition original, CapabilityChoice[] scales, CapabilityChoice[] cameras) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    CapabilityChoice scale = scales.First(x => x.Capability?.InstanceId == original.ScaleInstanceId);
    CapabilityChoice camera = cameras.First(x => x.Capability?.InstanceId == original.CameraInstanceId);
    public DeliveryPosition Original { get; } = original;
    public string Id => Original.Id;
    public string ReaderDeviceId => Original.ReaderDeviceId;
    public CapabilityChoice[] Scales { get; } = scales;
    public CapabilityChoice[] Cameras { get; } = cameras;
    public CapabilityChoice Scale { get => scale; set { scale = value; PropertyChanged?.Invoke(this, new(nameof(Scale))); } }
    public CapabilityChoice Camera { get => camera; set { camera = value; PropertyChanged?.Invoke(this, new(nameof(Camera))); } }
    public DeliveryPosition Build() => Original with { ScaleInstanceId = Scale.Capability?.InstanceId, CameraInstanceId = Camera.Capability?.InstanceId };
}
public sealed record ReaderConfigurationDraft(DeviceBinding Original, CapabilityDraft Capability);
public sealed class ConfigurationPolicyDraft : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    readonly Dictionary<string, object?> values = [];
    T Get<T>([CallerMemberName] string key = "") => values.TryGetValue(key, out var v) && v is T typed ? typed : default!;
    void Set<T>(T value, [CallerMemberName] string key = "") { values[key] = value; PropertyChanged?.Invoke(this, new(key)); }
    public string StationCode { get => Get<string>(); set => Set(value); }
    public string SessionLifetimeMs { get => Get<string>(); set => Set(value); }
    public string BarcodePattern { get => Get<string>(); set => Set(value); }
    public string BarcodeExclusionPattern { get => Get<string>(); set => Set(value); }
    public bool RejectMultipleCodes { get => Get<bool>(); set => Set(value); }
    public string MultiCodeSeparator { get => Get<string>(); set => Set(value); }
    public BarcodeFilterPolicy BuildBarcodePolicy() => new(BarcodePattern, string.IsNullOrWhiteSpace(BarcodeExclusionPattern) ? null : BarcodeExclusionPattern,
        RejectMultipleCodes ? null : false, MultiCodeSeparator == ";" ? null : MultiCodeSeparator);
    public string DiagnosticLogDays { get => Get<string>(); set => Set(value); }
    public string HistoryDays { get => Get<string>(); set => Set(value); }
    public bool WeightRangeEnabled { get => Get<bool>(); set => Set(value); }
    public string MinimumWeight { get => Get<string>(); set => Set(value); }
    public string MaximumWeight { get => Get<string>(); set => Set(value); }
    public string QueueCapacity { get => Get<string>(); set => Set(value); }
    public string ReadTimeoutMs { get => Get<string>(); set => Set(value); }
    public string? WorkstationPage { get => Get<string?>(); set => Set(value is "" ? null : value); }
    public bool AutomaticHistoryCleanup { get => Get<bool>(); set => Set(value); }
    public string CleanupTimeZoneId { get => Get<string>(); set => Set(value); }
    public string CleanupHour { get => Get<string>(); set => Set(value); }
    public string TimeoutMs { get => Get<string>(); set => Set(value); }
    public string MaximumOperations { get => Get<string>(); set => Set(value); }
    public string ResidentHistory { get => Get<string>(); set => Set(value); }
    public string MinimumFreeMiB { get => Get<string>(); set => Set(value); }
    internal ParcelConfiguration ApplyParameters(ParcelConfiguration c)
    {
        var readTimeout = Integer(ReadTimeoutMs, UiText.Get("DraftError.ReadTimeout"), SystemParameterDefaults.MinimumReadTimeoutMs, SystemParameterDefaults.MaximumReadTimeoutMs);
        if (!decimal.TryParse(MinimumFreeMiB, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var reserve) || reserve < 1 || reserve > 1048576)
            throw new InvalidOperationException(UiText.Get("DraftError.FreeSpace"));
        var retention = (c.Retention ?? new ParcelRetentionPolicy()) with
        {
            ResidentHistory = Integer(ResidentHistory, UiText.Get("DraftError.Resident"), 1, 10000),
            MinimumFreeBytes = checked((long)(reserve * 1048576)),
            DiagnosticLogDays = DiagnosticLogDays.Length == 0 ? null : Integer(DiagnosticLogDays, UiText.Get("DraftError.LogDays"), 1, 3650),
            HistoryDays = HistoryDays.Length == 0 ? null : Integer(HistoryDays, UiText.Get("DraftError.History"), 7, 30)
        };
        return c with
        {
            StationCode = StationCode,
            SessionLifetimeMs = !BusinessDesktopCatalog.For(c.ApplicationId).UsesLegacyWeightAndQueueFields || c.Login is null ? c.SessionLifetimeMs : Integer(SessionLifetimeMs, UiText.Get("DraftError.Lifetime"), 100, 86400000),
            BarcodeFilter = string.IsNullOrWhiteSpace(BarcodePattern) && string.IsNullOrWhiteSpace(BarcodeExclusionPattern) && RejectMultipleCodes && MultiCodeSeparator == ";" ? null : BuildBarcodePolicy(),
            WeightRange = !BusinessDesktopCatalog.For(c.ApplicationId).UsesLegacyWeightAndQueueFields ? c.WeightRange : BuildWeightRange(),
            QueueCapacity = !BusinessDesktopCatalog.For(c.ApplicationId).UsesLegacyWeightAndQueueFields ? c.QueueCapacity : Integer(QueueCapacity, UiText.Get("DraftError.Queue"), 1, 4096),
            ReadTimeoutMs = readTimeout == c.EffectiveReadTimeoutMs ? c.ReadTimeoutMs : readTimeout,
            WorkstationPage = WorkstationPage,
            TimeoutMs = !BusinessDesktopCatalog.For(c.ApplicationId).UsesLegacyWeightAndQueueFields ? c.TimeoutMs : Integer(TimeoutMs, UiText.Get("DraftError.Timeout"), 100, 30000),
            MaximumOperations = !BusinessDesktopCatalog.For(c.ApplicationId).UsesLegacyWeightAndQueueFields ? c.MaximumOperations : Integer(MaximumOperations, UiText.Get("DraftError.Maximum"), 1, 100000),
            Retention = c.Retention is null && retention == new ParcelRetentionPolicy() ? null : retention,
            OperationsPolicy = BusinessDesktopCatalog.For(c.ApplicationId).UsesScanAndBarcodePolicy ? BuildOperations(c.OperationsPolicy) : c.OperationsPolicy
        };
    }
    public WeightSource WeightSource { get => Get<WeightSource>(); set => Set(value); }
    public WeightUnit Unit { get => Get<WeightUnit>(); set => Set(value); }
    public WeightValidity Validity { get => Get<WeightValidity>(); set => Set(value); }
    public UploadStrategy UploadStrategy { get => Get<UploadStrategy>(); set => Set(value); }
    public string Precision { get => Get<string>(); set => Set(value); }
    public string ConfiguredWeight { get => Get<string>(); set => Set(value); }
    public string MaximumAgeMs { get => Get<string>(); set => Set(value); }
    public string WaitTimeoutMs { get => Get<string>(); set => Set(value); }
    public string ImageBytes { get => Get<string>(); set => Set(value); }
    public string TotalBytes { get => Get<string>(); set => Set(value); }
    public string MaximumPending { get => Get<string>(); set => Set(value); }

    (string History, string Logs, bool Cleanup)? beforeStorageProtection;
    internal bool StorageProtectionSelected => beforeStorageProtection is not null;
    internal string StorageProtectionChanges() => UiText.Get("Field.StorageProtectionHelp");
    internal void SetRecommendedStorageProtection(bool enabled)
    {
        if (enabled == StorageProtectionSelected) return;
        if (enabled)
        {
            beforeStorageProtection = (HistoryDays, DiagnosticLogDays, AutomaticHistoryCleanup);
            HistoryDays = DiagnosticLogDays = "14";
            AutomaticHistoryCleanup = true;
        }
        else if (beforeStorageProtection is { } previous)
        {
            beforeStorageProtection = null;
            (HistoryDays, DiagnosticLogDays, AutomaticHistoryCleanup) = previous;
        }
    }
    internal static ConfigurationPolicyDraft From(ParcelConfiguration c) => new()
    {
        StationCode = c.StationCode ?? SystemParameterDefaults.StationCode(c.StationId),
        SessionLifetimeMs = c.SessionLifetimeMs.ToString(CultureInfo.InvariantCulture),
        BarcodePattern = c.BarcodeFilter?.Pattern ?? "",
        BarcodeExclusionPattern = c.BarcodeFilter?.ExclusionPattern ?? "",
        DiagnosticLogDays = c.Retention?.DiagnosticLogDays?.ToString(CultureInfo.InvariantCulture) ?? "",
        HistoryDays = c.Retention?.HistoryDays?.ToString(CultureInfo.InvariantCulture) ?? "",
        RejectMultipleCodes = c.BarcodeFilter?.RejectMultipleCodes ?? true,
        MultiCodeSeparator = c.BarcodeFilter?.MultiCodeSeparator ?? ";",
        WeightRangeEnabled = c.WeightRange is not null,
        MinimumWeight = c.WeightRange?.Minimum.ToString(CultureInfo.InvariantCulture) ?? "",
        MaximumWeight = c.WeightRange?.Maximum.ToString(CultureInfo.InvariantCulture) ?? "",
        QueueCapacity = c.QueueCapacity.ToString(CultureInfo.InvariantCulture),
        ReadTimeoutMs = c.EffectiveReadTimeoutMs.ToString(CultureInfo.InvariantCulture),
        WorkstationPage = c.WorkstationPage,
        AutomaticHistoryCleanup = c.OperationsPolicy?.AutomaticHistoryCleanup == true,
        CleanupTimeZoneId = (c.OperationsPolicy ?? StationShiftSchedule.Default).TimeZoneId,
        CleanupHour = (c.OperationsPolicy ?? StationShiftSchedule.Default).CleanupHour.ToString(CultureInfo.InvariantCulture),
        TimeoutMs = c.TimeoutMs.ToString(CultureInfo.InvariantCulture),
        MaximumOperations = c.MaximumOperations.ToString(CultureInfo.InvariantCulture),
        ResidentHistory = (c.Retention?.ResidentHistory ?? SystemParameterDefaults.ResidentHistory).ToString(CultureInfo.InvariantCulture),
        MinimumFreeMiB = ((c.Retention?.MinimumFreeBytes ?? SystemParameterDefaults.MinimumFreeBytes) / 1048576m).ToString(CultureInfo.InvariantCulture),
        WeightSource = c.Weight.Source,
        Unit = c.Weight.Unit,
        Validity = c.WeightValidity ?? WeightValidity.UntilDispatch,
        Precision = c.Weight.Precision.ToString(CultureInfo.InvariantCulture),
        ConfiguredWeight = c.Weight.ConfiguredValue?.ToString(CultureInfo.InvariantCulture) ?? "",
        MaximumAgeMs = c.Weight.MaximumAgeMs.ToString(CultureInfo.InvariantCulture),
        WaitTimeoutMs = c.Weight.WaitTimeoutMs.ToString(CultureInfo.InvariantCulture),
        UploadStrategy = c.Images?.Strategy ?? UploadStrategy.BeforeMain,
        ImageBytes = (c.Images?.MaximumBytes ?? 4194304).ToString(CultureInfo.InvariantCulture),
        TotalBytes = (c.Images?.TotalBytes ?? 33554432).ToString(CultureInfo.InvariantCulture),
        MaximumPending = (c.Images?.MaximumPending ?? 32).ToString(CultureInfo.InvariantCulture)
    };
    internal static int Integer(string text, string label, int minimum, int maximum = int.MaxValue) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= minimum && value <= maximum
        ? value : throw new InvalidOperationException(UiText.Format("DraftError.Integer", label, minimum, maximum));
    internal StationOperationsPolicy? BuildOperations(StationOperationsPolicy? original)
    {
        var baseline = original ?? StationShiftSchedule.Default;
        var result = baseline with
        {
            AutomaticHistoryCleanup = AutomaticHistoryCleanup,
            TimeZoneId = CleanupTimeZoneId,
            CleanupHour = Integer(CleanupHour, UiText.Get("DraftError.Hour"), 0, 23),
        };
        var errors = StationShiftSchedule.Validate(result);
        if (errors.Length != 0) throw new InvalidOperationException(UiText.Get("DraftError.TimeZone"));
        if (result.AutomaticHistoryCleanup && HistoryDays.Length == 0) throw new InvalidOperationException(UiText.Get("DraftError.Retention"));
        return original is null && result == baseline ? null : result;
    }
    internal sealed class WeightLimitException(string field, string message) : InvalidOperationException(message)
    {
        internal string Field { get; } = field;
    }

    internal WeightPolicy BuildWeight()
    {
        decimal? configured = null;
        if (WeightSource == WeightSource.Configured)
        {
            if (!decimal.TryParse(ConfiguredWeight, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) || number <= 0 || number > 100000) throw new InvalidOperationException(UiText.Get("DraftError.Weight"));
            configured = number;
        }
        var precision = Integer(Precision, UiText.Get("DraftError.Precision"), 0, 6);
        if (configured is { } value && decimal.Round(value, precision) != value) throw new InvalidOperationException(UiText.Get("DraftError.TooPrecise"));
        return new(WeightSource, Unit, precision, configured, Integer(MaximumAgeMs, UiText.Get("DraftError.Age"), 100, 60000), Integer(WaitTimeoutMs, UiText.Get("DraftError.Wait"), 100, 300000));
    }
    internal ParcelWeightRange? BuildWeightRange()
    {
        if (!WeightRangeEnabled) return null;
        if (WeightSource == WeightSource.Disabled) throw new InvalidOperationException(UiText.Get("DraftError.Source"));
        if (!decimal.TryParse(MinimumWeight, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var min) || min < 0 || min > 100000)
            throw new WeightLimitException(nameof(MinimumWeight), UiText.Get("DraftError.Minimum"));
        if (!decimal.TryParse(MaximumWeight, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var max) || max <= 0 || max < min || max > 100000)
            throw new InvalidOperationException(UiText.Get("DraftError.Upper"));
        var weight = BuildWeight();
        if (decimal.Round(min, weight.Precision) != min) throw new WeightLimitException(nameof(MinimumWeight), UiText.Get("DraftError.LowPrecision"));
        if (decimal.Round(max, weight.Precision) != max) throw new InvalidOperationException(UiText.Get("DraftError.HighPrecision"));
        if (weight.ConfiguredValue is { } value && (value < min || value > max)) throw new InvalidOperationException(UiText.Get("DraftError.Range"));
        return new(min, max);
    }
}

public partial class ParcelViewModel
{
    ParcelConfiguration? structuredBase;
    public SmParameterAudience ParameterAudience { get; set; }
    bool EditsStationAdvanced => ParameterAudience == SmParameterAudience.Field;
    public ParameterEditorModel? ParameterEditor { get; private set; }
    void RebuildParameterEditor()
    {
        ParameterEditor = StructuredPolicy is null ? null : new(StructuredPolicy, structuredBase!.ApplicationId,
            ReaderDrafts.Select(r => r.Capability).ToArray(), CapabilityDrafts.ToArray(),
            (p, samples) => ServiceAsync(() => application.TestBarcodeFilterAsync(p, samples)), structuredBase.StationId,
            (application as IParcelConfigurationLocationApplication)?.ConfigurationLocations,
            ConfigurationRoles.Single(r => r.Kind == "login"), ConfigurationRoles.ToArray())
        {
            CameraSerialReader = (ip, engine) => ServiceAsync(() => application.ReadCameraSerialAsync(ip, engine)),
            CameraDiscoverer = engine => ServiceAsync(() => application.DiscoverCamerasAsync(engine)),
            DisplayPreferences = BusinessDesktopCatalog.For(structuredBase.ApplicationId).UsesStationDisplayPreferences ? SmPreferences : null,
            EditsStationAdvanced = EditsStationAdvanced
        };
        Changed(nameof(ParameterEditor));
    }
    CapabilityCatalog? installedCatalog;
    string configurationAuthority = "未加载", savedCandidate = "", validationState = UiText.Get("DraftError.Unchecked");
    public bool HasLoadedConfiguration => configurationAuthority != "未加载";
    public async Task EnsureMaintenanceLoadedAsync() { await RequireManagementModeAsync(); if (!HasLoadedConfiguration) await LoadCapabilitiesAsync(); }
    public bool CanEditFormConfiguration => IsManagementMode && configurationAuthority == "结构化表单";
    public bool CanEditStructuredConfiguration => configurationAuthority == "结构化表单";
    public bool HasStructuredConfiguration => structuredBase is not null;
    public bool AdvancedConfigurationReadOnly => configurationAuthority != "高级JSON";
    public ObservableCollection<ReaderConfigurationDraft> ReaderDrafts { get; } = [];
    public ObservableCollection<PositionConfigurationDraft> PositionDrafts { get; } = [];
    public ObservableCollection<CapabilityRoleDraft> ConfigurationRoles { get; } = [];
    public ConfigurationPolicyDraft? StructuredPolicy { get; private set; }
    bool SupportsNewKind(string kind)
    {
        var id = structuredBase?.ApplicationId ?? Snapshot?.ApplicationId;
        if (BusinessDesktopCatalog.For(id).HidesUnboundSecondaryCapabilities) return false;
        if (kind == "login") return !CapabilityDrafts.Any(c => c.Kind == kind);
        if (kind == "observation") return false;
        if (kind is "weight" or "camera") return CapabilityDrafts.Count(c => c.Kind == kind) < (structuredBase?.Topology?.Positions.Length ?? 1) + 1;
        return kind is "plc" or "upload" or "integration" && !(id == "direct-plc" && kind == "integration") && !CapabilityDrafts.Any(c => c.Kind == kind);
    }
    public System.Windows.Visibility ImageSettingsVisibility => !BusinessDesktopCatalog.For(structuredBase?.ApplicationId ?? Snapshot?.ApplicationId).HidesUnboundSecondaryCapabilities || structuredBase?.Images is not null ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public string[] NewCapabilityKinds => installedCatalog?.Providers.Where(x => SupportsNewKind(x.Kind)).Select(x => x.Kind).Distinct().ToArray() ?? [];
    public string NewCapabilityKind { get; set; } = "weight";
    public string ParameterConfigurationSummary => (HasUnsavedConfiguration || HasUnsavedDisplayPreferences ? UiText.Get("DraftError.Changed") : UiText.Get("DraftError.Unchanged")) + " · " + validationState + " · " +
        (Snapshot?.Configuration.Pending is not null ? UiText.Get("DraftError.Restart") : UiText.Get("DraftError.Nothing")) + " · " +
        (!Fresh || Snapshot?.Configuration.Confirmation is not { Required: false } || Snapshot?.Configuration.Status == "ActivationFailed" ? UiText.Get("DraftError.Unconfirmed") : UiText.Get("DraftError.Applied")) +
        (Snapshot?.Configuration.Failure is { } failure ? UiText.Get("DraftError.Failure") + failure : "");
    public string ParameterEditStatus => (HasUnsavedConfiguration || HasUnsavedDisplayPreferences ? UiText.Get("DraftError.Unsaved") : UiText.Get("DraftError.Clean")) + "  ·  " + validationState +
        (Snapshot?.Configuration.Pending is not null ? UiText.Get("DraftError.Pending") : "") +
        (!Fresh ? UiText.Get("DraftError.Interrupted") : Snapshot?.Configuration.Failure is { } failure ? UiText.Get("DraftError.ApplyFailed") + failure :
            Snapshot?.Configuration.Confirmation is not { Required: false } ? UiText.Get("DraftError.Confirm") : "");
    public string ConfigurationEditorState
    {
        get
        {
            var state = UiText.Get("DraftError.Unread");
            if (configurationAuthority is "高级JSON" or "结构化表单")
                state = HasUnsavedConfiguration ? UiText.Get("DraftError.Modified") : UiText.Get("DraftError.Loaded");
            return UiText.Get("DraftError.Editor") + UiText.Get(configurationAuthority switch { "结构化表单" => "DraftError.Form", "高级JSON" => "DraftError.Json", _ => "DraftError.Unread" }) + " · " + state + " · " + validationState + "\n" + DraftRevisionState + UiText.Get("DraftError.Current") + (Snapshot?.Configuration.Status ?? UiText.Get("DraftError.Unread")) + UiText.Get("DraftError.Help");
        }
    }
    void EditorChanged() { SetConfigurationCheckSummary(null); validationState = UiText.Get("DraftError.Recheck"); Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary)); Changed(nameof(HasUnsavedConfiguration)); }
    public void NotifyConfigurationEditorState()
    { Changed(nameof(HasConfigurationActivationNotice)); Changed(nameof(ConfigurationActivationOutcome)); Changed(nameof(ConfigurationActivationBannerText)); Changed(nameof(HasUnsavedConfiguration)); Changed(nameof(HasLoadedConfiguration)); Changed(nameof(CanEditFormConfiguration)); Changed(nameof(CanEditStructuredConfiguration)); Changed(nameof(HasStructuredConfiguration)); Changed(nameof(AdvancedConfigurationReadOnly)); Changed(nameof(StructuredPolicy)); Changed(nameof(ImageSettingsVisibility)); Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary)); }
    void LoadStructuredConfiguration(ParcelConfiguration c, CapabilityCatalog catalog)
    {
        ParcelBindings.RequireRegisteredConfiguration(c);
        // Construct every reference and selection before changing the current editing
        // authority. A malformed JSON draft must remain intact and editable on failure.
        var drafts = (c.CapabilityInstances ?? []).Concat(ParcelBindings.All(c)).DistinctBy(x => x.InstanceId)
            .Select(b => new CapabilityDraft(b.Kind, catalog.Providers, b, false)).ToArray();
        CapabilityChoice[] LocalChoices(string kind, string? empty = null) => [new(empty ?? UiText.Get("DraftError.NoBinding"), null), .. drafts.Where(x => x.Kind == kind).Select(x => new CapabilityChoice(x.InstanceId, x))];
        CapabilityRoleDraft LocalRole(string role, string kind, CapabilityBinding? binding)
        {
            var choices = LocalChoices(kind);
            var visible = !BusinessDesktopCatalog.For(c.ApplicationId).HidesUnboundSecondaryCapabilities || kind is not ("plc" or "camera" or "upload") || binding is not null;
            return new(role, kind, choices, choices.Single(x => x.Capability?.InstanceId == binding?.InstanceId), visible);
        }
        var readers = new List<ReaderConfigurationDraft>(); var readerIndex = 0;
        foreach (var reader in ParcelBindings.Readers(c))
        {
            var binding = CapabilityDraft.BuiltInReaderBinding(reader, "reader." + (++readerIndex), catalog);
            readers.Add(new(reader, new("observation", catalog.Providers, binding, true, ParcelBindings.Positions(c).Single(p => p.ReaderDeviceId == reader.DeviceId).Id)));
        }
        CapabilityRoleDraft[] roles = [LocalRole(UiText.Get("DraftError.Login"), "login", c.Login), LocalRole(UiText.Get("DraftError.Scale"), "weight", c.Scale),
            LocalRole(UiText.Get("DraftError.Upstream"), "integration", c.Wcs), LocalRole("PLC", "plc", c.Plc), LocalRole(UiText.Get("DraftError.Camera"), "camera", c.Images?.Camera), LocalRole(UiText.Get("DraftError.Upload"), "upload", c.Images?.Uploader)];
        var positions = ParcelBindings.Positions(c).Select(position => new PositionConfigurationDraft(position, LocalChoices("weight", UiText.Get("DraftError.UseScale")), LocalChoices("camera", UiText.Get("DraftError.UseCamera")))).ToArray();
        var policy = ConfigurationPolicyDraft.From(c);
        foreach (var item in drafts.Concat(readers.Select(r => r.Capability))) item.ConfigureLater = ParcelConnectionSetup.IsDeferred(c, item.Kind == "observation" ? item.Target : item.InstanceId);
        structuredBase = c; configurationReviewBaseline = c; configurationAuthority = "结构化表单"; validationState = UiText.Get("DraftError.Unchecked");
        CapabilityDrafts.Clear(); ReaderDrafts.Clear(); PositionDrafts.Clear(); ConfigurationRoles.Clear();
        foreach (var draft in drafts) { draft.PropertyChanged += (_, _) => EditorChanged(); CapabilityDrafts.Add(draft); }
        foreach (var reader in readers) { reader.Capability.PropertyChanged += (_, _) => EditorChanged(); ReaderDrafts.Add(reader); }
        foreach (var role in roles) { role.PropertyChanged += (_, _) => EditorChanged(); ConfigurationRoles.Add(role); }
        foreach (var position in positions) { position.PropertyChanged += (_, _) => EditorChanged(); PositionDrafts.Add(position); }
        StructuredPolicy = policy; StructuredPolicy.PropertyChanged += (_, _) => EditorChanged();
        try { savedCandidate = Wire.Encode(BuildStructuredConfiguration()); }
        catch (InvalidOperationException) { savedCandidate = Wire.Encode(c); }
        var scanPolicyChanged = BusinessDesktopCatalog.For(c.ApplicationId).UsesScanAndBarcodePolicy &&
            ParcelBindings.Readers(c).Any(r => r.Driver == "tcp-line" && r.Parameters?.GetValueOrDefault("entity.mode", "observe-only") != "line");
        AcceptEditorBaseline();
        if (c.StationCode is null || scanPolicyChanged)
        {
            savedEditorSignature = "";
            validationState = scanPolicyChanged ? UiText.Get("DraftError.Prepared") : UiText.Get("DraftError.Defaults");
        }
        RebuildParameterEditor(); NotifyConfigurationEditorState();
    }
    CapabilityChoice[] Choices(string kind, string? empty = null) => [new(empty ?? UiText.Get("DraftError.NoBinding"), null), .. CapabilityDrafts.Where(x => x.Kind == kind).Select(x => new CapabilityChoice(x.InstanceId, x))];
    void AddRole(string role, string kind, CapabilityBinding? binding)
    {
        var choices = Choices(kind); var selected = choices.Single(x => x.Capability?.InstanceId == binding?.InstanceId);
        var item = new CapabilityRoleDraft(role, kind, choices, selected); item.PropertyChanged += (_, _) => EditorChanged(); ConfigurationRoles.Add(item);
    }
    public ParcelConfiguration BuildStructuredConfiguration()
    {
        var c = structuredBase ?? throw new InvalidOperationException(UiText.Get("DraftError.Load"));
        if (configurationAuthority != "结构化表单") throw new InvalidOperationException(UiText.Get("DraftError.JsonActive"));
        var bindings = CapabilityDrafts.Select(x => x.Build()).ToArray();
        if (bindings.Select(x => x.InstanceId).Distinct().Count() != bindings.Length) throw new InvalidOperationException(UiText.Get("DraftError.Duplicate"));
        CapabilityBinding? Role(string kind) => ConfigurationRoles.Single(x => x.Kind == kind).Selection.Capability is { } draft ? bindings.Single(x => x.InstanceId == draft.InstanceId) : null;
        var readerBindings = ReaderDrafts.Select(x => x.Capability.BuildReader(c.ApplicationId)).ToArray();
        foreach (var binding in bindings.Concat(readerBindings)) ParcelBindings.RequireRegisteredBinding(binding);
        var readers = ReaderDrafts.Select((x, i) =>
        {
            var b = readerBindings[i];
            if (b.Target != x.Original.DeviceId || !b.Enabled) throw new InvalidOperationException(UiText.Get("DraftError.Device"));
            return x.Original with { Driver = b.Implementation, Parameters = b.Implementation is "tcp-line" or "hikrobot-mvs" or "hikrobot-idmvs" or "hikrobot-mvs-reader" ? b.Parameters : null };
        }).ToArray();
        var policy = StructuredPolicy ?? throw new InvalidOperationException(UiText.Get("DraftError.Policy"));
        var camera = Role("camera"); var uploader = Role("upload");
        if (camera is null && uploader is not null) throw new InvalidOperationException(UiText.Get("DraftError.ImageRequired"));
        long total = 0;
        if (camera is not null && (!long.TryParse(policy.TotalBytes, NumberStyles.None, CultureInfo.InvariantCulture, out total) || total <= 0 || total > 268435456)) throw new InvalidOperationException(UiText.Get("DraftError.ImageLimit"));
        var image = camera is null ? null : new ImagePolicy(camera, uploader, ConfigurationPolicyDraft.Integer(policy.ImageBytes, UiText.Get("DraftError.MaxBytes"), 1, 4194304), policy.UploadStrategy, total, ConfigurationPolicyDraft.Integer(policy.MaximumPending, UiText.Get("DraftError.PendingImages"), 1, 256));
        if (image is not null && image.TotalBytes < image.MaximumBytes) throw new InvalidOperationException(UiText.Get("DraftError.TooSmall"));
        var originalInventory = (c.CapabilityInstances ?? []).Select(x => x.InstanceId).ToHashSet();
        var originalAll = ParcelBindings.All(c).Select(x => x.InstanceId).ToHashSet();
        var roleIds = ConfigurationRoles.Select(x => x.Selection.Capability?.InstanceId).OfType<string>().ToHashSet();
        var inventory = bindings.Where(x => originalInventory.Contains(x.InstanceId) || !originalAll.Contains(x.InstanceId) || !roleIds.Contains(x.InstanceId)).ToArray();
        var deferred = StartupConfigurationDraft.DeferredConnectionIds(ReaderDrafts.Select(r => r.Capability), CapabilityDrafts);
        var edited = policy.ApplyParameters(c) with
        {
            DeferredConnections = deferred ?? (c.DeferredConnections is { Length: 0 } ? c.DeferredConnections : null),
            Reader = readers.Single(x => x.DeviceId == c.Reader.DeviceId),
            Topology = new(readers, PositionDrafts.Select(x => x.Build()).ToArray()),
            CapabilityInstances = inventory.Length == 0 && c.CapabilityInstances is null ? null : inventory,
            Login = Role("login"),
            Scale = Role("weight"),
            Wcs = Role("integration"),
            Plc = Role("plc"),
            Weight = !BusinessDesktopCatalog.For(c.ApplicationId).UsesLegacyWeightAndQueueFields ? c.Weight : policy.BuildWeight(),
            WeightValidity = !BusinessDesktopCatalog.For(c.ApplicationId).UsesLegacyWeightAndQueueFields ? c.WeightValidity : policy.Validity,
            Images = image,
        };
        return SmParameterOwnership.ProjectCandidate(configurationReviewBaseline ?? c, edited, ParameterAudience,
            includeStationAdvanced: EditsStationAdvanced);
    }
    public Task AddCapabilityInstanceAsync()
    {
        if (configurationAuthority != "结构化表单") throw new InvalidOperationException(UiText.Get("DraftError.LoadForm"));
        var catalog = installedCatalog ?? throw new InvalidOperationException(UiText.Get("DraftError.LoadList"));
        if (!NewCapabilityKinds.Contains(NewCapabilityKind)) throw new InvalidOperationException(UiText.Get("DraftError.ChooseType"));
        var number = 1; while (CapabilityDrafts.Any(x => x.InstanceId == NewCapabilityKind + "." + number)) number++;
        var draft = new CapabilityDraft(NewCapabilityKind, catalog.Providers, null, false) { InstanceId = NewCapabilityKind + "." + number };
        draft.PropertyChanged += (_, _) => EditorChanged(); CapabilityDrafts.Add(draft); RebuildConfigurationSelections(); RebuildParameterEditor(); EditorChanged();
        Message = UiText.Get("DraftError.Added"); return Task.CompletedTask;
    }
    public Task RemoveCapabilityInstanceAsync(CapabilityDraft? draft)
    {
        if (configurationAuthority != "结构化表单" || draft is null) throw new InvalidOperationException(UiText.Get("DraftError.Select"));
        if (ConfigurationRoles.Any(x => x.Selection.Capability == draft) || PositionDrafts.Any(x => x.Scale.Capability == draft || x.Camera.Capability == draft)) throw new InvalidOperationException(UiText.Get("DraftError.Bound"));
        CapabilityDrafts.Remove(draft); RebuildConfigurationSelections(); RebuildParameterEditor(); EditorChanged(); Message = UiText.Get("DraftError.Removed"); return Task.CompletedTask;
    }
    void RebuildConfigurationSelections()
    {
        var roles = ConfigurationRoles.Select(x => (x.Role, x.Kind, Binding: x.Selection.Capability)).ToArray();
        var positions = PositionDrafts.Select(x => x.Build()).ToArray(); ConfigurationRoles.Clear(); PositionDrafts.Clear();
        foreach (var item in roles)
        {
            var choices = Choices(item.Kind); var role = new CapabilityRoleDraft(item.Role, item.Kind, choices, choices.Single(x => x.Capability == item.Binding));
            role.PropertyChanged += (_, _) => EditorChanged(); ConfigurationRoles.Add(role);
        }
        foreach (var position in positions)
        {
            var item = new PositionConfigurationDraft(position, Choices("weight", UiText.Get("DraftError.UseScale")), Choices("camera", UiText.Get("DraftError.UseCamera")));
            item.PropertyChanged += (_, _) => EditorChanged(); PositionDrafts.Add(item);
        }
    }
    public async Task ValidateStructuredConfigurationAsync()
    {
        if (ParameterEditor is { } identityEditor && !await identityEditor.PrepareCameraIdentitiesAsync()) return;
        if (ParameterEditor?.ValidateFields() == false) { validationState = UiText.Get("DraftError.Correct"); Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary)); Message = validationState; return; }
        var candidate = BuildStructuredConfiguration(); var signature = ConfigurationEditSignature(); var receipt = await ServiceAsync(() => application.ValidateConfigurationAsync(candidate));
        if (ConfigurationEditSignature() != signature) { validationState = UiText.Get("DraftError.Stale"); Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary)); Message = validationState; return; }
        validationState = receipt.Status == "Validated" ? UiText.Get("DraftError.Valid") : ChineseInterfaceText.ParameterMessage(receipt.Reason, UiText.Get("DraftError.Invalid"));
        if (receipt.Status != "Validated") ParameterEditor?.Report(receipt.Reason);
        Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary)); Message = UiText.Get("DraftError.Review") + validationState + UiText.Get("DraftError.NotSaved");
    }
    public async Task SaveStructuredConfigurationAsync()
    {
        RequireFreshSnapshot();
        if (ParameterEditor is { } identityEditor && !await identityEditor.PrepareCameraIdentitiesAsync()) return;
        if (ParameterEditor?.ValidateFields() == false) { validationState = UiText.Get("DraftError.Failed"); Changed(nameof(ConfigurationEditorState)); Changed(nameof(ParameterConfigurationSummary)); Message = validationState; return; }
        var expected = RequireDraftRevision(); var candidate = BuildStructuredConfiguration(); var signature = ConfigurationEditSignature();
        var authority = configurationAuthority; var document = ConfigurationDraft;
        var result = await SubmitConfigurationAsync(expected, candidate);
        if (result.Status is "PendingRestart" or "Effective")
        {
            savedEditorSignature = signature; savedCandidate = Wire.Encode(candidate);
            if (configurationAuthority == authority && ConfigurationDraft == document && ConfigurationEditSignature() == signature) ConfigurationDraft = savedCandidate;
        }
    }
    public async Task LoadStructuredFromJsonAsync()
    {
        if (configurationAuthority != "高级JSON") throw new InvalidOperationException(UiText.Get("DraftError.UseJson"));
        RequireDraftRevision(); var sourceJson = ConfigurationDraft; var c = Wire.Decode<ParcelConfiguration>(sourceJson);
        if (c.SchemaVersion != 3 || c.Topology is null) throw new InvalidOperationException(UiText.Get("DraftError.Format"));
        var catalog = installedCatalog ?? throw new InvalidOperationException(UiText.Get("DraftError.LoadList"));
        var validation = await ServiceAsync(() => application.ValidateConfigurationAsync(c));
        if (validation.Status != "Validated") { Message = UiText.Get("DraftError.JsonError") + validation.Status + " · " + validation.Reason; return; }
        // The operator may continue typing during validation. Adopt only the exact
        // document inspected by this action; leave a newer JSON draft untouched.
        if (ConfigurationDraft != sourceJson) { Message = UiText.Get("DraftError.Updated"); return; }
        var originalReviewBaseline = configurationReviewBaseline;
        LoadStructuredConfiguration(c, catalog);
        configurationReviewBaseline = originalReviewBaseline ?? c;
        savedEditorSignature = ""; savedCandidate = ""; EditorChanged(); Message = UiText.Get("DraftError.Adopted");
    }
    public Task SwitchToAdvancedConfigurationAsync()
    {
        if (configurationAuthority == "结构化表单") ConfigurationDraft = Wire.Encode(BuildStructuredConfiguration());
        else if (configurationAuthority == "未加载") throw new InvalidOperationException(UiText.Get("DraftError.BeforeSwitch"));
        configurationAuthority = "高级JSON"; Changed(nameof(ConfigurationDraft)); NotifyConfigurationEditorState(); Message = UiText.Get("DraftError.JsonOnly"); return Task.CompletedTask;
    }
    public async Task SaveAdvancedConfigurationAsync()
    {
        RequireAdvancedConfigurationAuthority(); RequireFreshSnapshot(); var expected = RequireDraftRevision();
        var submittedJson = ConfigurationDraft; var candidate = Wire.Decode<ParcelConfiguration>(submittedJson); var reason = ConfigurationReason;
        var receipt = await SubmitConfigurationAsync(expected, candidate);
        if (receipt.Status is "PendingRestart" or "Effective") savedCandidate = submittedJson;
    }
    void RequireFormConfigurationAuthority()
    { if (!CanEditFormConfiguration) throw new InvalidOperationException(UiText.Get("DraftError.FormLocked")); }
    void RequireAdvancedConfigurationAuthority()
    { if (configurationAuthority != "高级JSON") throw new InvalidOperationException(UiText.Get("DraftError.ReadOnly")); }

}
