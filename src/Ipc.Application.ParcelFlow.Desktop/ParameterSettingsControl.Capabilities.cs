using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using Ipc.Application.Contracts;
namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class ParameterSettingsControl
{
    void BuildCapabilities(ParameterEditorModel m)
    {
        foreach (var reader in m.Readers)
        {
            var page = Page(2, reader.Role switch { "left" => "左相机", "right" => "右相机", _ => reader.Role + " 读码实例" }, "");
            if (m.DesktopProfile.UsesStationCameraConfiguration) page.Body.Children.Add(Text("填写要使用的相机；另一台不使用时留空。"));
            Capability(page, reader);
        }
        if (m.Readers.Length == 0)
        {
            var missing = Page(2, "缺少读码实例", "没有找到这台相机的配置，请用原安装包修复软件。");
            if (MaintenanceRequested is not null) { var open = new Button { Content = "查看实例与角色绑定…", HorizontalAlignment = HorizontalAlignment.Left }; open.Click += (_, _) => MaintenanceRequested?.Invoke(this, EventArgs.Empty); missing.Body.Children.Add(open); }
        }
        foreach (var component in m.Components.Where(c => (!FirstConfiguration || c.Bound) && (!m.DesktopProfile.HidesUnboundSecondaryCapabilities || c.Kind is not ("login" or "weight" or "plc" or "camera" or "upload"))))
        {
            var page = Page(ParameterOwnership.ObjectCategory(component), ParameterOwnership.IsRcs(component) ? "RCS 服务" : FirstConfiguration ? m.ComponentName(component) : m.ComponentLabel(component),
                ParameterOwnership.IsRcs(component) && m.DesktopProfile.UsesRcsOnlyConfiguration ? "左右投递位共用这个 RCS 地址。保存后按提示重连或重启。" : "保存并重启软件后生效。");
            if (!ParameterOwnership.IsRcs(component))
                foreach (var role in m.ComponentRoles)
                {
                    PropertyChangedEventHandler renamed = (_, e) =>
                    {
                        if (e.PropertyName != nameof(CapabilityRoleDraft.Selection)) return;
                        var previous = page.Title;
                        page.Title = FirstConfiguration ? m.ComponentName(component) : m.ComponentLabel(component);
                        if (lastPages.GetValueOrDefault(page.Category) == previous) lastPages[page.Category] = page.Title;
                        RefreshAvailablePages();
                    };
                    role.PropertyChanged += renamed; unsubscribe.Add(() => role.PropertyChanged -= renamed);
                }
            Capability(page, component);
            if (!ParameterOwnership.IsRcs(component)) continue;
            var references = new StackPanel();
            foreach (var p in component.Parameters.Where(p => ParameterOwnership.Category(component, p.Field.Key) != 3))
            {
                // References stay read-only; each field has one writable location.
                var row = new DockPanel { Margin = new(0, 4, 0, 8) };
                var camera = p.Field.Key switch { "left-bcr-code" => "左相机", "right-bcr-code" => "右相机", _ => null };
                var jump = new Button { Content = "前往" + (camera ?? ParameterOwnership.CategoryName(ParameterOwnership.Category(component, p.Field.Key))), Style = (Style)Resources["ParameterQuietAction"] };
                jump.Click += (_, _) => NavigateTo(component.InstanceId + "/" + p.Field.Key); DockPanel.SetDock(jump, Dock.Right); row.Children.Add(jump);
                var value = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new(0), Background = System.Windows.Media.Brushes.Transparent, Padding = new(0), MinHeight = 28 };
                if (p.IsSensitive) value.Text = "已隐藏";
                else value.SetBinding(TextBox.TextProperty, new Binding("Value") { Source = p, Mode = BindingMode.OneWay });
                var item = new StackPanel(); item.Children.Add(Text((camera is null ? "" : camera + " · ") + ParameterLabel(p))); item.Children.Add(value); row.Children.Add(item); references.Children.Add(row);
            }
            page.Body.Children.Add(Text("心跳正常只说明 RCS 可以连接；格口未确认的包裹不会自动重发。"));
            page.Body.Children.Add(new Expander { Header = "其他页面的相关设置", Content = references, Margin = new(0, 20, 24, 0) });
        }
    }
    sealed record ProviderChoice(string Label, Ipc.Platform.CapabilityDescriptor Provider);
    void Capability(ObjectPage page, CapabilityDraft draft)
    {
        if (!BusinessDesktopCatalog.For(Model?.ApplicationId).UsesStationCameraConfiguration || draft.Kind != "observation") RuntimeSummary(page, draft);
        if (BusinessDesktopCatalog.For(Model?.ApplicationId).UsesStationCameraConfiguration && draft.Kind == "observation")
        {
            var sdkSelected = draft.Provider?.Implementation == "hikrobot-mvs-reader";
            var identity = new TextBox { Text = UiText.Get(sdkSelected ? "Param.NativeReader" : "Param.NativeReaderLegacyBinding"), IsReadOnly = true, MinHeight = 40 };
            Field(Form(page), "相机驱动", identity, null, draft.InstanceId + "/Provider", page);
            locations[draft.InstanceId] = locations[draft.InstanceId + "/Provider"];
            if (!sdkSelected)
            {
                if (!SmParameterOwnership.Show(Audience, draft.InstanceId + "/Provider"))
                {
                    page.Body.Children.Add(Text("请在运维工具的专业参数中核对相机驱动。"));
                    CameraCode(page, draft);
                    return;
                }
                page.Body.Children.Add(Text("这台相机的设置来自旧版本。请点击下方按钮重新配置，再填写 IP；序列号将在保存时自动读取，相机编码和另一台相机不受影响。"));
                var sdk = draft.Providers.SingleOrDefault(p => p.Implementation == "hikrobot-mvs-reader");
                var useSdk = new Button { Content = UiText.Get("Param.ConfigureNativeReader"), MinHeight = 44, IsEnabled = sdk is not null, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 12, 0, 0) };
                AutomationProperties.SetAutomationId(useSdk, draft.InstanceId + "/ApplyProviderChange");
                useSdk.Click += (_, _) => { draft.ProposeProvider(sdk!); draft.ApplyProviderChange(); };
                page.Body.Children.Add(useSdk);
                if (sdk is null) page.Body.Children.Add(Text("当前安装缺少海康 SDK 相机入口，请使用完整的当前安装包修复。"));
                CameraCode(page, draft);
                return; // Never mix old TCP fields with a proposed SDK connection.
            }
            page.Body.Children.Add(Text("填写相机 IP，保存时自动读取并保存序列号。不使用这台相机时，清空 IP。"));
        }
        if (draft.Role == "default-scale")
        {
            var optional = new CheckBox { Content = "绑定此可选能力", MinHeight = 38 };
            optional.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(draft.Bound)) { Source = draft, Mode = BindingMode.TwoWay }); page.Body.Children.Add(optional);
        }
        var fixedRcs = BusinessDesktopCatalog.For(Model?.ApplicationId).UsesRcsOnlyConfiguration && draft.Kind == "integration";
        if (fixedRcs && !draft.Providers.Contains(draft.Provider!))
        {
            page.Body.Children.Add(Text("此连接不适用于当前 SM。请重新配置 RCS 服务，并填写实际服务地址。"));
            var rcs = draft.Providers.SingleOrDefault();
            var configure = new Button { Content = "配置 RCS 服务", MinHeight = 44, IsEnabled = rcs is not null, HorizontalAlignment = HorizontalAlignment.Left };
            configure.Click += (_, _) => { draft.ProposeProvider(rcs!); draft.ApplyProviderChange(); if (!Uri.TryCreate(draft.Target, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")) draft.Target = ""; };
            page.Body.Children.Add(configure);
            return;
        }
        var choices = draft.Providers.Where(p => !Model!.DesktopProfile.UsesStationCameraConfiguration || draft.Kind != "observation" || p.Implementation == "hikrobot-mvs-reader").Where(p => !FirstConfiguration || p == draft.Provider || p.Implementation != "manual" && !p.Implementation.StartsWith("reference-", StringComparison.Ordinal)).Select(p => new ProviderChoice(p.Implementation == "tcp-line" ? "TCP/IP（换行收码）" : p.Implementation is "manual" or "reference-integration" ? "本地模拟" : p.Contract == "SPORTMASTER-RCS-SORTER-v1" ? "RCS 服务" : p.Implementation == "hikrobot-mvs-reader" ? UiText.Get("Param.NativeReader") : p.Implementation is "hikrobot-idmvs" or "extension:hikrobot.idmvs-reader/idmvs-reader" ? "海康智能读码器（MvCodeReader SDK）" : ChineseInterfaceText.CapabilityKind(p.Kind), p)).ToArray();
        if (!fixedRcs && (draft.Kind is "observation" or "integration" && choices.Length > 1 || draft.Provider is null || !choices.Any(c => c.Provider == draft.Provider)))
        {
            var providers = new ComboBox { ItemsSource = choices, SelectedItem = choices.SingleOrDefault(x => x.Provider == draft.Provider), DisplayMemberPath = "Label", MinHeight = 38 };
            var providerForm = Form(page);
            Field(providerForm, draft.Kind == "observation" ? "相机连接方式" : draft.Kind == "integration" ? "服务连接方式" : "选择已安装组件", providers, null, draft.InstanceId + "/Provider", page);
            var change = new StackPanel { Margin = new(0, 4, 0, 16) };
            var consequence = draft.Kind == "observation"
                ? "还未切换。确认后会清空这台相机的连接参数并改用新方式的默认值，需要重新填写；相机编码和另一台相机不受影响。"
                : "还未切换。确认后会清空这项连接的参数（服务地址保留），需要重新填写。";
            var proposal = Text(""); change.Children.Add(proposal);
            var actions = new WrapPanel { Margin = new(0, 8, 0, 0) };
            var apply = new Button { Content = "切换并重置参数", MinHeight = 40 };
            var cancel = new Button { Content = "取消切换", MinHeight = 40, Margin = new(8, 0, 0, 0) };
            AutomationProperties.SetAutomationId(apply, draft.InstanceId + "/ApplyProviderChange");
            AutomationProperties.SetAutomationId(cancel, draft.InstanceId + "/CancelProviderChange");
            apply.Click += (_, _) => draft.ApplyProviderChange();
            cancel.Click += (_, _) => { draft.CancelProviderChange(); providers.SelectedItem = choices.SingleOrDefault(x => x.Provider == draft.Provider); };
            actions.Children.Add(apply); actions.Children.Add(cancel); change.Children.Add(actions); providerForm.Children.Add(change);
            void RefreshProposal()
            {
                change.Visibility = draft.ProviderChangePending ? Visibility.Visible : Visibility.Collapsed;
                proposal.Text = "准备切换为：" + choices.SingleOrDefault(x => x.Provider == draft.ProposedProvider)?.Label + "。" + consequence;
            }
            var restoringSelection = false;
            providers.SelectionChanged += (_, _) =>
            {
                if (restoringSelection || providers.SelectedItem is not ProviderChoice selected) return;
                draft.ProposeProvider(selected.Provider);
                // Until confirmed, the selector and parameter form both identify
                // the current provider. The separate proposal names the new one.
                restoringSelection = true;
                try { providers.SelectedItem = choices.SingleOrDefault(x => x.Provider == draft.Provider); }
                finally { restoringSelection = false; }
            };
            PropertyChangedEventHandler proposed = (_, e) => { if (e.PropertyName == nameof(CapabilityDraft.ProviderChangePending)) RefreshProposal(); };
            draft.PropertyChanged += proposed; unsubscribe.Add(() => draft.PropertyChanged -= proposed); RefreshProposal();
            locations[draft.InstanceId] = locations[draft.InstanceId + "/Provider"];
        }
        if (draft.Provider is null)
        {
            var issue = Text("缺少对应的组件，请用原安装包修复软件。"); issue.SetResourceReference(TextBlock.ForegroundProperty, "Danger"); page.Body.Children.Add(issue); return;
        }
        if (FirstConfiguration && (draft.Kind == "observation" && draft.Provider.Implementation == "manual" || draft.Kind == "integration" && draft.Provider.Implementation == "reference-integration"))
        {
            var missing = Text(draft.Kind == "observation"
                ? "请选择连接方式并填写参数。"
                : "当前是本地模拟。正式使用请在上方选择“RCS 服务”并填写地址。");
            missing.SetResourceReference(TextBlock.ForegroundProperty, "Warning"); page.Body.Children.Add(missing); return;
        }
        var isRcs = ParameterOwnership.IsRcs(draft);
        if (draft.Provider.Implementation is "hikrobot-mvs-reader" or "hikrobot-idmvs" or "extension:hikrobot.idmvs-reader/idmvs-reader")
            page.Body.Children.Add(Text(UiText.Get("Param.NativeReaderHelp")));
        if (draft.Kind != "observation") Input(Form(page, isRcs ? "服务连接" : "连接"), isRcs ? "服务地址 *" : ParameterOwnership.IsDriver(draft) ? "设备连接目标" : "组件连接目标", draft, "Target", draft.InstanceId + "/Target", page,
            ParameterOwnership.IsRcs(draft) ? "HTTP(S) 地址，路径为 /rcs/sorter/api。" : draft.TargetBoundary);
        var form = Form(page, draft.Kind == "observation" ? "连接" : isRcs ? "协议与心跳" : null);
        var advanced = new List<CapabilityParameter>();
        var dependencies = draft.Provider.Parameters.Select(p => p.AppliesWhenKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var dependency in draft.Parameters.Where(p => dependencies.Contains(p.Field.Key)))
        {
            PropertyChangedEventHandler changed = (_, e) => { if (e.PropertyName == nameof(CapabilityParameter.Value)) Render(); };
            dependency.PropertyChanged += changed; unsubscribe.Add(() => dependency.PropertyChanged -= changed);
        }
        foreach (var p in draft.Parameters.Where(p => ParameterOwnership.Category(draft, p.Field.Key) == page.Category))
        {
            if (Model!.DesktopProfile.UsesStationCameraConfiguration && draft.Kind == "observation" &&
                !SmParameterOwnership.Show(Audience, draft.InstanceId + "/" + p.Field.Key)) continue;
            if (Model.DesktopProfile.UsesStationCameraConfiguration && draft.Provider.Implementation == "hikrobot-mvs-reader" && p.Field.Key is "entity.mode" or "acquisition.trigger") continue;
            if (!Ipc.Platform.ExtensionSchema.IsApplicable(draft.Provider.Parameters, draft.Parameters.ToDictionary(x => x.Field.Key, x => x.Value), p.Field)) continue;
            if (draft.IsSimpleCamera && p.Field.Key == "reader.engine") continue;
            if (p.Field.Key is "decision" or "reply-mode" or "complete-on-query") advanced.Add(p);
            else if (draft.Kind == "observation" && !p.Field.Required && (p.Field.Key is "queue.capacity" or "queue.maximum-code-bytes" or "code.encoding" or "image.nodes" or "image.maximum-payload-bytes" or "motion.still-ms")) advanced.Add(p);
            else Parameter(form, page, draft, p);
        }
        if (draft.Kind == "observation")
        {
            CameraCode(page, draft, form);
        }
        if (advanced.Count > 0) { var advancedForm = AdvancedForm(page, isRcs ? "请求编号区间" : draft.Kind == "observation" ? "高级设置" : "模拟调试选项"); foreach (var p in advanced) Parameter(advancedForm, page, draft, p); }

        if (draft.Kind == "observation" && draft.Provider.Implementation == "manual")
        {
            var missing = Text("请选择连接方式并填写参数。");
            missing.SetResourceReference(TextBlock.ForegroundProperty, "Warning"); page.Body.Children.Insert(0, missing);
        }
        // Type/version/instance/contract are support metadata, not connection inputs.
    }
    void CameraCode(ObjectPage page, CapabilityDraft draft, Panel? fields = null)
    {
        var mappings = Model!.Components.Where(ParameterOwnership.IsRcs).SelectMany(c => c.Parameters.Where(p => p.Field.Key == draft.Role + "-bcr-code").Select(p => (Component: c, Parameter: p))).ToArray();
        if (mappings.Length == 0) return;
        var form = fields ?? Form(page);
        foreach (var mapping in mappings)
        {
            Parameter(form, page, mapping.Component, mapping.Parameter);
            if (locations.TryGetValue(draft.InstanceId + "/device.serial", out var serial) && serial.Row is { } serialRow &&
                locations[mapping.Component.InstanceId + "/" + mapping.Parameter.Field.Key].Row is { } codeRow)
            {
                var serialIndex = form.Children.IndexOf(serialRow);
                if (serialIndex >= 0) { form.Children.Remove(codeRow); form.Children.Insert(serialIndex + 1, codeRow); }
            }
        }
    }
    static string ParameterLabel(CapabilityParameter p) => ChineseInterfaceText.ParameterName(p.Field.Key, p.EditorLabel);

    static string? ParameterHint(CapabilityParameter p) => p.Field.Key switch
    {
        "zone-id" or "project-id" or "device.ip" or "no-dest-to-exp" => null,
        "left-bcr-code" or "right-bcr-code" => UiText.Get("Param.CameraCodeHint"),
        "device.serial" => UiText.Get("Param.CameraSerialHelp"),
        "heartbeat-interval-ms" => UiText.Get("Param.HeartbeatHint"),
        "request-timeout-ms" => UiText.Get("Param.RequestTimeoutHint"),
        "motion.still-ms" => UiText.Get("Param.StillHint"),
        _ => null
    };
    sealed class BooleanChoice : INotifyPropertyChanged
    {
        readonly string labelKey;

        public BooleanChoice(string value, string labelKey)
        {
            Value = value;
            this.labelKey = labelKey;
            PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, "Item[]");
        }

        public string Value { get; }
        public string Label => UiText.Get(labelKey);
        public event PropertyChangedEventHandler? PropertyChanged;
        void LanguageChanged(object? sender, PropertyChangedEventArgs args) => PropertyChanged?.Invoke(this, new(nameof(Label)));
    }
    void Parameter(Panel form, ObjectPage page, CapabilityDraft draft, CapabilityParameter p)
    {
        if (ParameterOwnership.IsRcs(draft) && p.Field.Key == "quantity") return;
        var path = draft.InstanceId + "/" + p.Field.Key;
        var chuteMode = ParameterOwnership.IsRcs(draft) && p.Field.Key == RcsRequestPolicy.DestinationChuteCode
            ? draft.Parameters.Single(x => x.Field.Key == RcsRequestPolicy.DestinationMode) : null;
        var required = p.Field.Required || chuteMode is not null;
        var label = (draft.Provider?.Implementation is "hikrobot-idmvs" or "hikrobot-mvs-reader" && p.Field.Key == "entity.mode" ? UiText.Get("Param.ReadoutMode") : ParameterLabel(p)) + (SectionLayout || string.IsNullOrEmpty(p.Field.Unit) || p.Field.Key is "heartbeat-interval-ms" or "request-timeout-ms" ? "" : "（" + p.Field.Unit + "）") + (required ? " *" : "");
        var help = ParameterHint(p);
        if (draft.IsSimpleCamera && p.Field.Key == "device.serial")
        {
            var read = new Button { Content = UiText.Get("Param.ReadSerialAgain"), MinHeight = 44, Margin = new(12, 0, 0, 0) };
            AutomationProperties.SetAutomationId(read, draft.InstanceId + "/ReadCameraSerial");
            DockPanel.SetDock(read, Dock.Right);
            var value = new TextBox { IsReadOnly = true, MinHeight = 40, TextWrapping = TextWrapping.Wrap };
            value.SetBinding(TextBox.TextProperty, new Binding("Value") { Source = p, Mode = BindingMode.OneWay });
            read.Click += (_, _) =>
            UiAsyncGuard.Run(async () =>
            {
                var model = Model!; read.IsEnabled = false;
                try { await model.ReadCameraIdentityAsync(draft); }
                catch (Exception error) { if (ReferenceEquals(Model, model)) model.ReportField("驱动", draft.InstanceId + "/device.ip", ChineseInterfaceText.ParameterMessage(error.Message, "读取失败，请检查相机 IP、网络和供电。")); }
                finally { read.IsEnabled = true; }
            }, "ParameterSettingsControl.read.Click");
            Field(form, label, value, help, path, page);
            ((Panel)value.Parent).Children.Insert(0, read);
        }
        else if (p.IsSensitive)
        {
            // PasswordBox keeps the existing reference masked. Never replace it
            // with a display sentinel, clear it on navigation, or expose it to UIA.
            var box = new PasswordBox { Password = p.Value, MaxLength = p.EditorMaximumLength, MinHeight = 38, MaxWidth = 400, FontSize = UiTypography.Body, VerticalContentAlignment = VerticalAlignment.Center };
            box.PasswordChanged += (_, _) => { if (p.Value != box.Password) p.Value = box.Password; };
            PropertyChangedEventHandler changed = (_, e) => { if (e.PropertyName == nameof(p.Value) && box.Password != p.Value) box.Password = p.Value; };
            p.PropertyChanged += changed; unsubscribe.Add(() => p.PropertyChanged -= changed);
            Field(form, label, box, "敏感内容已隐藏。" + (p.Field.ReadOnly ? "此字段只读。" : ""), path, page);
        }
        else if (p.Field.Type == "boolean")
        {
            BooleanChoice[] values = (ParameterOwnership.IsRcs(draft), p.Field.Key) switch
            {
                (true, "no-dest-to-exp") => [new("true", "Param.SendToException"), new("false", "Param.KeepAtPosition")],
                (true, RcsRequestPolicy.DestinationMode) => [new("false", "Param.RcsAssignsChute"), new("true", "Param.SpecifyChute")],
                _ => [new("false", "Common.DisabledSetting"), new("true", "Work.Enable")]
            };
            var choice = new ComboBox { ItemsSource = values, DisplayMemberPath = "Label", SelectedValuePath = "Value", MinHeight = 44 };
            choice.SetBinding(ComboBox.SelectedValueProperty, new Binding("Value") { Source = p, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
            Field(form, label, choice, help, path, page);
        }
        else if (p.Field.Type == "string-list" && p.Field.Choices is { Length: > 0 }) ChoiceList(form, label, p, path, page, help);
        else if (p.Field.Type == "choice") Choice(form, label, p, "Value", p.Field.Choices!, path, page, help);
        else
        {
            var box = Input(form, label, p, "Value", path, page, help, p.IsList); box.MaxLength = p.EditorMaximumLength; box.IsReadOnly = p.Field.ReadOnly; if (p.Field.Type == "integer" && !SectionLayout) box.MaxWidth = 240;
        }
        var requirements = ChineseInterfaceText.ParameterMessage(p.EditorHelp, help ?? "请按字段说明填写。");
        locations[path] = locations[path] with { Help = requirements + " " + help };
        var accessibleHelp = string.IsNullOrEmpty(help) || help == requirements ? requirements : help + "\n" + requirements;
        AutomationProperties.SetHelpText(locations[path].Control, accessibleHelp);
        locations[path].Control.ToolTip = accessibleHelp;
        locations[path].Control.IsEnabled = !p.Field.ReadOnly;
        if (chuteMode is not null)
        {
            var row = locations[path].Row!;
            bool Visible() => chuteMode.Value == "true";
            locations[path] = locations[path] with { Applicable = Visible };
            void Update() { row.Visibility = Visible() ? Visibility.Visible : Visibility.Collapsed; RefreshSearch(); }
            PropertyChangedEventHandler changed = (_, e) => { if (e.PropertyName == nameof(chuteMode.Value)) Update(); };
            chuteMode.PropertyChanged += changed; unsubscribe.Add(() => chuteMode.PropertyChanged -= changed);
            Update();
        }
    }
}
