using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using Ipc.Application.Contracts;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using Microsoft.Win32;

namespace Ipc.Desktop;

public sealed class BackupSetsWindow : StartupWorkflowWindow
{
    readonly ICompleteBackupSetMaintenance maintenance;
    readonly TextBox directory;
    readonly DataGrid sets = new() { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, MinHeight = 120, MaxHeight = 300, RowHeight = 44 };
    readonly TextBox detail = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinHeight = 70, MaxHeight = 160 };
    readonly Button export, delete, select;
    (string Backup, string Identity)? pendingDeletion;
    (string Backup, string Identity, string Target)? pendingExport;
    internal Func<StartupBackupItem, bool> ConfirmDeletion { get; set; }
    public string? SelectedBackup { get; private set; }
    public BackupSetsWindow(ICompleteBackupSetMaintenance maintenance, string initialDirectory, bool selectForRestore = false, string? applicationId = null) : base(UiText.Get("Ops.BackupAndRestore"), applicationId: applicationId)
    {
        this.maintenance = maintenance; Width = 880; Height = 690;
        ConfirmDeletion = item => MessageBox.Show(this, "仅删除这份备份的数据库和原配套清单，不可撤销；活动恢复引用、未知内容和占用余项保留。\n" + item.Path,
            "删除所选完整备份", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK;
        Note("一份完整备份包含数据库与配套恢复内容。交付会复制并核验整份备份；原集保留。残缺集和孤立数据库不能用于恢复。删除只处理所选原清单，未知文件保留。");
        directory = Field(UiText.Get("BackupSet.Directory"), initialDirectory, _ => { });
        var chooseDirectory = new Button { Content = UiText.Get("Ops.ChooseBackupDirectory"), MinHeight = 44, Margin = new(8, 0, 0, 0) };
        chooseDirectory.Click += async (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = UiText.Get("BackupSet.Directory") };
            if (picker.ShowDialog(this) != true) return;
            directory.Text = picker.FolderName;
            await Run(Read);
        };
        Body.Children.Remove(directory); var sourceRow = new DockPanel(); DockPanel.SetDock(chooseDirectory, Dock.Right); sourceRow.Children.Add(chooseDirectory); sourceRow.Children.Add(directory); Body.Children.Add(sourceRow);
        foreach (var (header, property, format) in new[] { ("BackupSet.Time", "At", "g"), ("BackupSet.Size", "Bytes", "N0"), ("BackupSet.Status", "StatusText", "") })
            sets.Columns.Add(new DataGridTextColumn
            {
                Header = UiText.Get(header), Binding = new System.Windows.Data.Binding(property) { StringFormat = format },
                Width = new DataGridLength(1, DataGridLengthUnitType.Star)
            });
        Body.Children.Add(sets); Body.Children.Add(detail);
        sets.SelectionChanged += (_, _) =>
        {
            detail.Text = sets.SelectedItem is StartupBackupItem item ? item.Path + "\n" + item.Summary : "";
            UpdateActions();
        };
        var read = Action("读取并核验", Read, readOnly: true);
        export = Action(UiText.Get("BackupSet.ExportTo"), async () =>
        {
            var selected = Selected("Verified");
            if (UnknownOutcome)
            {
                if (pendingExport is not { } pending || !pending.Backup.Equals(selected.Path, StringComparison.OrdinalIgnoreCase) || pending.Identity != selected.Identity)
                    throw new InstallationOutcomeUnknownException("先按原完整集和原目标核对上次交付。");
                var original = await Task.Run(() => maintenance.InspectBackupDeliveryAsync(pending.Backup, pending.Identity, pending.Target));
                ResolveKnownMaintenanceOutcome(); pendingExport = null; HideCompletedMaintenanceProgress();
                Message(original.Detail); detail.Text = original.Detail + "\n" + original.Path; return;
            }
            var picker = new OpenFolderDialog { Title = UiText.Get("BackupSet.ExportTo") };
            if (picker.ShowDialog(this) != true) return;
            var target = Path.Combine(picker.FolderName, Path.GetFileNameWithoutExtension(selected.Path) + "-backup");
            pendingDeletion = null; pendingExport = (selected.Path, selected.Identity!, target);
            var result = await RunMaintenance("复制整份备份并核验；原集保留。原目标：" + target, (p, t) => maintenance.ExportBackupSetAsync(selected.Path, selected.Identity!, target, p, t));
            pendingExport = null; HideCompletedMaintenanceProgress();
            detail.Text = result.Detail + "\n交付后的恢复选择：" + result.Path + "\n完整身份：" + result.Identity; Message(result.Detail);
        }, readOnly: true);
        delete = Action(UiText.Get("BackupSet.Delete"), async () =>
        {
            if (UnknownOutcome)
            {
                var original = pendingDeletion ?? throw new InstallationOutcomeUnknownException("先按原操作核对上次维护结果。");
                var parent = Path.GetDirectoryName(original.Backup)!;
                var items = await RunMaintenance(UiText.Format("BackupSet.CheckDeletionFor", original.Backup),
                    (p, t) => maintenance.ListBackupsAsync(parent, p, t), readOnly: true);
                directory.Text = parent; Bind(items, original.Backup);
                if (!ResolveDeletion(items, original))
                    throw new InstallationOutcomeUnknownException("未取得身份一致的原删除回执，原结果仍待核实；保留原范围，不提交删除。");
                return;
            }
            var selected = Selected("Verified", "Deleting", "OrphanDatabase", "InvalidOrIncomplete");
            if (!ConfirmDeletion(selected)) return;
            var deletion = (Backup: selected.Path, Identity: selected.Identity!);
            pendingExport = null; pendingDeletion = deletion;
            try
            {
                var result = await RunMaintenance("删除所选完整备份，冻结范围并保留原删除回执。", async (p, t) =>
                {
                    var receipt = await maintenance.DeleteBackupSetAsync(selected.Path, selected.Identity!, p, t);
                    if (!SameDeletion(selected, (receipt.Path, receipt.Identity)) || receipt.Status is not ("Deleted" or "Partial"))
                        throw new InstallationOutcomeUnknownException(UiText.Get("BackupSet.CheckDeletionResult"));
                    return receipt;
                });
                var row = selected with { Status = result.Status == "Deleted" ? "Deleted" : "Deleting", OriginalDeletionStatus = result.Status, Summary = result.Detail + "\n" + string.Join("\n", result.Remaining) };
                Bind(sets.Items.Cast<StartupBackupItem>().Select(i => SameDeletion(i, deletion) ? row : i).ToArray(), row.Path);
                pendingDeletion = null; HideCompletedMaintenanceProgress();
                detail.Text = row.Summary + "\n" + row.Path; Message(result.Detail);
            }
            catch
            {
                if (!UnknownOutcome) pendingDeletion = null;
                throw;
            }
        }, readOnly: true);
        select = Action("选择此备份恢复", () => { SelectedBackup = Selected("Verified").Path; Busy = false; DialogResult = true; return Task.CompletedTask; }, readOnly: true);
        select.Visibility = selectForRestore ? Visibility.Visible : Visibility.Collapsed;
        var close = Action("关闭", () => { Busy = false; Close(); return Task.CompletedTask; }, readOnly: true); close.IsCancel = true;
        foreach (var (button, id) in new[] { (read, "Read"), (export, "Export"), (delete, "Delete"), (select, "SelectRestore"), (close, "Close") }) AutomationProperties.SetAutomationId(button, "BackupSet." + id);
        Loaded += async (_, _) => { if (Directory.Exists(initialDirectory) && Path.GetPathRoot(initialDirectory) != initialDirectory) await Run(Read); };
        UpdateActions();
    }
    StartupBackupItem Selected(params string[] allowed)
    {
        if (sets.SelectedItem is not StartupBackupItem item || item.Identity is null || !allowed.Contains(item.Status)) throw new InvalidOperationException("先读取并选择可办理的完整备份；残缺或未知范围保留。");
        return item;
    }
    async Task Read()
    {
        var selected = (sets.SelectedItem as StartupBackupItem)?.Path;
        var selectedDirectory = directory.Text;
        var items = await RunMaintenance("只读核验完整备份及原删除结果，不复制或删除。", (p, t) => maintenance.ListBackupsAsync(selectedDirectory, p, t), readOnly: true);
        Bind(items, selected);
        if (UnknownOutcome && pendingDeletion is { } original && ResolveDeletion(items, original)) return;
        if (!UnknownOutcome) HideCompletedMaintenanceProgress();
        Message(UnknownOutcome ? "列表已读取；原维护结果仍待核实，请按原操作核对。" : "备份列表核验完成；选择备份后查看完整性和下一步。未完成的删除沿原清单继续。");
    }
    void Bind(StartupBackupItem[] items, string? selected)
    {
        sets.ItemsSource = items; sets.SelectedItem = items.SingleOrDefault(i => i.Path.Equals(selected, StringComparison.OrdinalIgnoreCase));
    }
    static bool SameDeletion(StartupBackupItem item, (string Backup, string Identity) original)
        => item.Path.Equals(original.Backup, StringComparison.OrdinalIgnoreCase) && item.Identity == original.Identity;
    bool ResolveDeletion(StartupBackupItem[] items, (string Backup, string Identity) original)
    {
        var receipt = items.SingleOrDefault(i => SameDeletion(i, original));
        if (receipt is null || receipt.Status is not ("Deleted" or "Deleting") && receipt.OriginalDeletionStatus != "NotStarted") return false;
        ResolveKnownMaintenanceOutcome(); pendingDeletion = null; HideCompletedMaintenanceProgress();
        detail.Text = receipt.Summary + "\n" + receipt.Path;
        Message(receipt.OriginalDeletionStatus == "NotStarted" ? "原删除已在提交前取消；当前位置以完整性核验结果为准。" :
            receipt.Status == "Deleted" ? "原备份删除已完成，原回执已核对。" : "原删除尚有余项；核对范围后可明确继续原清单。");
        return true;
    }
    void UpdateActions()
    {
        if (export is null) return;
        var item = sets.SelectedItem as StartupBackupItem;
        export.Content = UiText.Get(UnknownOutcome && pendingExport is not null ? "BackupSet.InspectExport" : "BackupSet.ExportTo");
        export.IsEnabled = item?.Status == "Verified" && (!UnknownOutcome || pendingDeletion is null && pendingExport?.Backup == item.Path);
        select.IsEnabled = item?.Status == "Verified" && !UnknownOutcome;
        delete.Content = UiText.Get(UnknownOutcome && pendingDeletion is not null ? "BackupSet.InspectDeletion" : item?.Status == "Deleting" ? "BackupSet.ContinueDeletion" : "BackupSet.Delete");
        delete.IsEnabled = UnknownOutcome ? pendingDeletion is not null : item?.CanDelete == true;
    }
    protected override void OperationCompleted() => UpdateActions();
}
