using Ipc.Presentation.Wpf;
using System.Globalization;
using System.Windows.Data;
using Ipc.Application.Contracts;

namespace Ipc.Application.ParcelFlow.Desktop;

// Display only; filters and commands retain the original enum/contract values.
public sealed class ParcelStateTextConverter : IMultiValueConverter
{
    // The second binding is the active language, so existing rows update on a language change.
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values[0] switch
        {
            "" => UiText.Get("HistoryState.All"),
            ParcelState state => ParcelViewModel.HistoryStateLabel(state),
            string text when Enum.TryParse<ParcelState>(text, out var state) && Enum.IsDefined(state) => ParcelViewModel.HistoryStateLabel(state),
            _ => UiText.Get("History.StateUnavailable")
        };

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class ParcelToneConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ParcelOperation op ? ParcelPresentation.Operation(op, true).Tone : ParcelPresentationTone.Neutral;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class RcsReturnedTaskIdConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var taskId = (value as ParcelOperation)?.Wcs?.Replies.LastOrDefault(r => r.Destination is not null)?.Destination?.TaskId;
        return string.IsNullOrWhiteSpace(taskId) ? "—" : taskId;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
