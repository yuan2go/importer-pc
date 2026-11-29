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
        WorkstationPages.ToteStation => toteWorkstation ??= new(this, new LocalToteSessionController(summary => RecordToteSession?.Invoke(summary))),
        _ => throw new ArgumentException(UiText.Format("Page.Invalid", ActiveWorkstationPage))
    };

    bool ShowingTote => ActiveWorkstationPage == WorkstationPages.ToteStation && ViewModel.SelectedPage == "workstation";
    internal bool ToteMuted => cueVolume == 0;
    internal void ToggleToteMute() => ApplyCueVolume(ToteMuted ? resumeCueVolume : 0);
    internal void OpenToteSettings() => StationSettings_Click(this, new RoutedEventArgs());
    internal void OpenToteHistory() => History_Click(this, new RoutedEventArgs());
    internal void FocusToteLane()
    {
        if (ShowingTote && CanRestoreBarcodeFocus)
            (RecentPosition() ?? ActiveLanes.FirstOrDefault(lane =>
                lane.DataContext is SupplyStationPositionViewModel { SupplyEnabled: true }))?.FocusBarcodeInput();
    }

    FaultQuickReferenceWindow? faultGuide;

    internal void OpenFaultGuide(string code = "")
    {
        if (faultGuide is null)
        {
            var window = new FaultQuickReferenceWindow { Owner = this };
            faultGuide = window;
            window.Closed += (_, _) => { faultGuide = null; RestoreBarcodeFocus(); };
            window.Find(code);
            window.Show();
        }
        else
        {
            faultGuide.Find(code);
            if (faultGuide.WindowState == WindowState.Minimized) faultGuide.WindowState = WindowState.Normal;
            faultGuide.Activate();
        }
    }

    void FaultGuide_Click(object sender, RoutedEventArgs args) => OpenFaultGuide();
    void FaultGuideForCode_Click(object sender, RoutedEventArgs args) => OpenFaultGuide(ViewModel.ActiveFaultCode);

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

    void UpdateWorkstationChrome()
    {
        if (ShowingTote)
        {
            ClassicHeader.Visibility = DailyNavigation.Visibility = NavigationToggle.Visibility = WorkstationFooter.Visibility = Visibility.Collapsed;
        }
        else
        {
            ClassicHeader.ClearValue(VisibilityProperty);
            DailyNavigation.ClearValue(VisibilityProperty);
            NavigationToggle.ClearValue(VisibilityProperty);
            WorkstationFooter.ClearValue(VisibilityProperty);
        }
    }

    void RefreshWorkstationContent() => toteWorkstation?.Refresh();
}
