using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.IO;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.ParcelFlow.Desktop;

// SM completion step: summarize actual source fields and an optional network-layer check.
// Network results are session state only and never edit the draft.
public sealed partial class ParameterSettingsControl
{
    readonly StackPanel readinessLines = new();
    readonly StackPanel networkResults = new() { Margin = new(0, 8, 0, 0) };
    TextBlock? sharedTargetNotice;
    string? networkFingerprint;
    bool networkChecking, readinessHooked;

    bool UsesFirstReadiness => FirstConfiguration && BusinessDesktopCatalog.For(Model?.ApplicationId).UsesFirstReadinessStep;

    CameraSlot[] CameraSlots() => (Model?.Readers ?? []).Where(r => r.IsSimpleCamera).Select(r => new CameraSlot(r.Role,
        r.Parameters.FirstOrDefault(p => p.Field.Key == "device.ip")?.Value ?? "", r.Parameters.FirstOrDefault(p => p.Field.Key == "device.serial")?.Value ?? "")).ToArray();
    string RcsTarget() => Model?.Components.FirstOrDefault(ParameterOwnership.IsRcs)?.Target ?? "";

    FrameworkElement ReadinessCard()
    {
        foreach (var content in new FrameworkElement[] { readinessLines, networkResults })
            if (content.Parent is Panel previous) previous.Children.Remove(content);
        var panel = new StackPanel();
        if (Model is { } model) panel.Children.Add(StorageProtectionCard(model));
        var heading = Text("配置检查结果", true);
        heading.Margin = new(0, 10, 0, 6);
        panel.Children.Add(heading);
        sharedTargetNotice = Text("");
        sharedTargetNotice.Visibility = Visibility.Collapsed;
        sharedTargetNotice.SetResourceReference(TextBlock.TextProperty, "Settings.PeerSharedTarget");
        AutomationProperties.SetAutomationId(sharedTargetNotice, "Settings.PeerSharedTargetNotice");
        panel.Children.Add(sharedTargetNotice);
        AutomationProperties.SetLiveSetting(readinessLines, AutomationLiveSetting.Polite);
        panel.Children.Add(readinessLines);
        var check = new Button { Content = "检查网络连接", MinHeight = 38, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 12, 0, 0), Style = (Style)Resources["ParameterQuietAction"] };
        AutomationProperties.SetHelpText(check, "只检查网络能否到达相机和 RCS 地址，不连接相机、不发送取格口请求。");
        check.Click += (_, _) => UiAsyncGuard.Run(() => CheckNetwork(check), "ParameterSettingsControl.check.Click");
        panel.Children.Add(check);
        panel.Children.Add(Text("仅测试网络连通性，相机采图与 RCS 心跳将在启动后校验。"));
        panel.Children.Add(networkResults);
        var card = Card(panel); card.Margin = new(0, 0, 0, 16);
        AutomationProperties.SetAutomationId(card, "Settings.ReadinessCard");
        return card;
    }

    CheckBox? storageProtectionOption;
    ParameterEditorModel? storageProtectionDefaultedFor;
    public bool ExistingConfiguration { get; set; }

    FrameworkElement StorageProtectionCard(ParameterEditorModel model)
    {
        var content = new StackPanel { Margin = new(0, 8, 0, 0) };
        var option = storageProtectionOption = new CheckBox { MinHeight = 44, VerticalContentAlignment = VerticalAlignment.Center,
            IsChecked = model.Policy.StorageProtectionSelected };
        option.SetResourceReference(ContentControl.ContentProperty, "Field.StorageProtection");
        option.SetResourceReference(ToolTipProperty, "Field.StorageProtectionHelp");
        AutomationProperties.SetAutomationId(option, "FirstConfig.RecommendedStorageProtection");
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        summary.Text = model.Policy.StorageProtectionChanges();
        AutomationProperties.SetAutomationId(summary, "FirstConfig.StorageProtectionChanges");
        summary.Visibility = option.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        content.Children.Add(option); content.Children.Add(summary);
        void Toggle()
        {
            try
            {
                var root = model.Locations?.DataDirectory;
                if (option.IsChecked == true && string.IsNullOrWhiteSpace(root)) throw new InvalidDataException();
                model.Policy.SetRecommendedStorageProtection(option.IsChecked == true);
                summary.Visibility = option.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
                summary.Text = model.Policy.StorageProtectionChanges();
                model.ValidateFields();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                option.IsChecked = false;
                summary.Visibility = Visibility.Visible;
                summary.SetResourceReference(TextBlock.TextProperty, "Field.StorageProtectionPath");
            }
        }
        option.Checked += (_, _) => Toggle();
        option.Unchecked += (_, _) => Toggle();
        return content;
    }

    FrameworkElement FirstTemplateButton(ParameterEditorModel model)
    {
        var panel = new Grid();
        var button = new Button { MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left, Margin = new(0, 0, 0, 8) };
        button.SetResourceReference(ContentControl.ContentProperty, "Field.ImportTemplate");
        AutomationProperties.SetAutomationId(button, "FirstConfig.ImportTemplate");
        var toast = new WorkstationToastHost { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetAutomationId(toast, "FirstConfig.TemplateToast");
        panel.Children.Add(button); panel.Children.Add(toast);
        button.Click += (_, _) =>
        UiAsyncGuard.Run(async () =>
        {
            if (Window.GetWindow(this) is not { } owner || model.BuildStartupCandidate is not { } build) return;
            var path = StationTemplateFiles.Select(owner, export: false);
            if (path is null) return;
            button.IsEnabled = false;
            try
            {
                var template = await Task.Run(() => StationTemplateFiles.ReadAsync(path));
                if (!ReferenceEquals(Model, model) || !IsLoaded) return;
                model.ApplyStationTemplate(build(), template, SmParameterAudience.Complete);
                toast.Show(UiText.Get("Field.TemplateImported"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            { toast.Show(UiText.Get("Field.TemplateImportFailed"), warning: true); }
            finally { button.IsEnabled = true; }
        }, "ParameterSettingsControl.button.Click");
        return panel;
    }

    void RefreshReadiness()
    {
        if (!UsesFirstReadiness) return;
        if (!ExistingConfiguration && Model is { } model && !ReferenceEquals(storageProtectionDefaultedFor, model) && storageProtectionOption is { } option)
        {
            storageProtectionDefaultedFor = model;
            var root = model.Locations?.DataDirectory;
            if (!model.Policy.AutomaticHistoryCleanup && Path.IsPathFullyQualified(root ?? ""))
                option.IsChecked = true;
        }
        var cameras = CameraSlots(); var target = RcsTarget();
        if (sharedTargetNotice is { } notice) _ = RefreshSharedTargetNoticeAsync(notice, cameras, target);
        var lines = FirstConfigurationReadiness.Lines(cameras, target);
        readinessLines.Children.Clear();
        foreach (var line in lines)
        {
            var row = new DockPanel { Margin = new(0, 4, 0, 4) };
            var source = Text(line.Source); source.Width = 96; source.FontWeight = UiTypography.Emphasis; DockPanel.SetDock(source, Dock.Left); row.Children.Add(source);
            var state = Text(line.State); state.SetResourceReference(TextBlock.ForegroundProperty, line.NeedsAttention ? "Warning" : "Muted"); row.Children.Add(state);
            readinessLines.Children.Add(row);
        }
        if (networkFingerprint is not null && networkFingerprint != FirstConfigurationReadiness.Fingerprint(cameras, target))
        {
            networkFingerprint = null; networkResults.Children.Clear();
            networkResults.Children.Add(Text("地址已修改，上次网络检查结果已作废，请重新检查。"));
        }
    }

    async Task RefreshSharedTargetNoticeAsync(TextBlock notice, CameraSlot[] cameras, string target)
    {
        notice.Visibility = Visibility.Collapsed;
        var fingerprint = FirstConfigurationReadiness.Fingerprint(cameras, target);
        var shared = await Task.Run(() => InstallationResourceBoundary.TryDetectPeerSharedTargets(target, cameras.Select(camera => camera.Ip)));
        if (ReferenceEquals(notice, sharedTargetNotice) && fingerprint == FirstConfigurationReadiness.Fingerprint(CameraSlots(), RcsTarget()))
            notice.Visibility = shared ? Visibility.Visible : Visibility.Collapsed;
    }

    async Task CheckNetwork(Button button)
    {
        if (networkChecking) return;
        var cameras = CameraSlots(); var target = RcsTarget();
        networkChecking = true; button.IsEnabled = false; networkResults.Children.Clear();
        networkResults.Children.Add(Text("正在检查网络（每项最多 10 秒）…"));
        try
        {
            var results = await FirstConfigurationReadiness.CheckNetworkAsync(cameras, target, CancellationToken.None);
            var fingerprint = FirstConfigurationReadiness.Fingerprint(cameras, target);
            if (fingerprint != FirstConfigurationReadiness.Fingerprint(CameraSlots(), RcsTarget()))
            {
                networkResults.Children.Clear(); networkResults.Children.Add(Text("检查期间地址已改变，请重新检查当前设置。")); networkFingerprint = null; return;
            }
            networkResults.Children.Clear();
            if (results.Length == 0) networkResults.Children.Add(Text("还没有填写相机或 RCS 地址，无需检查。"));
            foreach (var result in results)
            {
                var line = Text(result.Source + "（" + result.Target + "）：" + result.Text);
                line.SetResourceReference(TextBlock.ForegroundProperty, result.Reached ? "Success" : "Warning");
                networkResults.Children.Add(line);
            }
            networkResults.Children.Add(Text("检查时间 " + DateTime.Now.ToString("HH:mm:ss")));
            networkFingerprint = fingerprint;
        }
        finally { networkChecking = false; button.IsEnabled = true; }
    }
}
