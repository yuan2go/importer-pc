namespace Ipc.Application.Sportmaster.Desktop;

// The portable fixture uses the default workstation page and does not construct WPF views.
public static class Presentation
{
    public static string BuildDefaultWorkstationPage => Ipc.Application.Contracts.WorkstationPages.SupplyStation;
}
