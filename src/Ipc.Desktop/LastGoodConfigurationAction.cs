using System.Windows;
using Ipc.Application.Contracts;
using Ipc.Presentation.Wpf;

namespace Ipc.Desktop;

internal static class LastGoodConfigurationAction
{
    public static async Task<string> Run(Window owner, IStartupMaintenance maintenance)
    {
        var expected = await Task.Run(maintenance.FindLastGoodConfiguration);
        if (expected is null) return UiText.Get("Maintenance.NoLastGood");
        if (MessageBox.Show(owner, UiText.Get("Maintenance.ConfirmLastGood"), UiText.Get("Maintenance.RestoreLastGood"),
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return "";
        await Task.Run(() => maintenance.RestoreLastGoodConfigurationAsync(expected));
        return UiText.Get("Maintenance.LastGoodRestored");
    }
}
