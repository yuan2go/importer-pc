using System.ComponentModel;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

public partial class SupplyStationWindow
{
    partial void InitializeLanguage()
    {
        SetResourceReference(TitleProperty, InstallationIdentity.IsTest ? "Window.WorkstationTest" : "Window.Workstation");
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, "Item[]");
        ViewModel.AppearancePreferencesApplied += ShowSavedAppearance;
        Closed += (_, _) =>
        {
            PropertyChangedEventManager.RemoveHandler(UiText.Current, LanguageChanged, "Item[]");
            ViewModel.AppearancePreferencesApplied -= ShowSavedAppearance;
        };
    }

    void LanguageChanged(object? sender, PropertyChangedEventArgs args)
    {
        ViewModel.RefreshLanguage();
        RefreshRoundHistoryLanguage();
        ApplyNavigation();
        RefreshWorkstationContent();
    }
}
