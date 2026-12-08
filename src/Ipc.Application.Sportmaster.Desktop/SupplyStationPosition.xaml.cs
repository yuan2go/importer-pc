using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Ipc.Application.Sportmaster.Desktop;

public partial class SupplyStationPosition : StationLaneControl
{
    public SupplyStationPosition()
    {
        InitializeComponent();
        InitializeLaneInput(BarcodeEntry, SubmitBarcode, RebaseInput, CurrentBarcode, InputFeedback);
    }

    void CurrentSlot_Click(object sender, MouseButtonEventArgs e) => CopyCurrentSlot_Click(sender, e);

    void CopyCurrentSlot_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SupplyStationPositionViewModel { ShowConfirmedTask: true } position)
            Host?.CopyChute(position.DisplaySlot);
    }

    void EnableSupply_Click(object sender, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (DataContext is SupplyStationPositionViewModel p)
        {
            await p.SetSupplyEnabledAsync(true);
            if (Window.GetWindow(this)?.IsActive == true) FocusBarcodeInput();
        }
    }, _ => InputFeedback.Text = UiText.Get("Ops.ActionFailed"));
    void DisableSupply_Click(object sender, RoutedEventArgs e)
    => UiAsyncGuard.Run(async () =>
    {
        if (DataContext is SupplyStationPositionViewModel p) await p.SetSupplyEnabledAsync(false);
    }, _ => InputFeedback.Text = UiText.Get("Ops.ActionFailed"));
    void New_Click(object sender, RoutedEventArgs e) { if (DataContext is SupplyStationPositionViewModel p) p.NewParcel(); }
    void Emit_Click(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { if (Host is { } h && DataContext is SupplyStationPositionViewModel p) await h.ViewModel.EmitPositionAsync(p); }, _ => InputFeedback.Text = UiText.Get("Ops.ActionFailed"));
    void Reconcile_Click(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { if (Host is { } h && DataContext is SupplyStationPositionViewModel p) await h.ViewModel.ReconcilePositionAsync(p); }, _ => InputFeedback.Text = UiText.Get("Ops.ActionFailed"));
    void Continue_Click(object sender, RoutedEventArgs e) => UiAsyncGuard.Run(async () =>
    { if (Host is { } h && DataContext is SupplyStationPositionViewModel p) await h.ViewModel.ContinuePositionAsync(p); }, _ => InputFeedback.Text = UiText.Get("Ops.ActionFailed"));
}

/// <summary>Keeps a multiline RCS response selectable in a viewport sized to whole text lines.</summary>
public sealed class RejectionMessageBox : TextBox
{
    protected override Size ArrangeOverride(Size arrangeBounds)
    {
        var line = FontFamily.LineSpacing * FontSize;
        var lines = Math.Floor(arrangeBounds.Height / line);
        if (lines >= 1)
            arrangeBounds.Height = lines * line;
        return base.ArrangeOverride(arrangeBounds);
    }
}
