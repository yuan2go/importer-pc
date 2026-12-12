using System.Windows;
using Ipc.Application.Contracts;

namespace Ipc.Application.Sportmaster.Desktop;

public partial class SupplyStationWindow
{
    ToteSupplyStationWindow? toteWorkstation;
    public Action<ToteSessionSummary>? RecordToteSession { get; set; }

    FrameworkElement WorkstationContent() => ActiveWorkstationPage switch
    {
        WorkstationPages.SupplyStation => workContent,
        WorkstationPages.ToteStation => toteWorkstation ??= new(this, new LocalToteSessionController((IParcelProductionFacts)ViewModel.Application, summary => RecordToteSession?.Invoke(summary))),
        _ => throw new ArgumentException(UiText.Format("Page.Invalid", ActiveWorkstationPage))
    };

    bool ShowingTote => ActiveWorkstationPage == WorkstationPages.ToteStation && ViewModel.SelectedPage == "workstation";
    internal void FocusToteLane()
    {
        if (ShowingTote && CanRestoreBarcodeFocus)
            PreferredLane()?.FocusBarcodeInput();
    }

    internal bool IsActiveToteCode(string code) => ShowingTote && toteWorkstation?.MatchesContainer(code) == true;

    void CheckRcs_Click(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(() => CheckRcsConnectionAsync(), _ => ViewModel.Message = UiText.Get("Ops.ActionFailed"));

    internal async Task CheckRcsConnectionAsync()
    {
        if (await ViewModel.CheckRcsAsync() is { } feedback)
            ToastHost.Show(feedback);
    }

    internal void CopyChute(string chute)
    {
        if (string.IsNullOrWhiteSpace(chute)) return;
        try
        {
            Clipboard.SetText(chute);
            ToastHost.Show(UiText.Format("Work.ChuteCopied", chute));
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            ToastHost.Show(UiText.Get("Work.ClipboardUnavailable"), warning: true);
        }
    }

    internal void ShowSavedAppearance(bool theme, bool language)
    {
        if ((theme || language) && settingsWindow?.IsVisible != true)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, new Action(() =>
                ToastHost.Show(UiText.Get(theme && language ? "Settings.PreferencesApplied" : theme ? "Settings.ThemeApplied" : "Settings.LanguageApplied"))));
    }

    void RefreshWorkstationContent() => toteWorkstation?.Refresh();
}
