using System.Windows;
using System.Windows.Input;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.Sportmaster.Desktop;

public static class FaultQuickReference
{
    public static IReadOnlyList<string> Codes { get; } = Array.AsReadOnly(new[] { "CP-UNKNOWN", "CP-CONFIG", "CP-RESTORE", "CP-STORAGE", "CP-HEALTH" });

    internal static IEnumerable<FaultCard> Read() => Codes.Select(code =>
    {
        var prefix = "Field.Fault." + code[3..];
        return new FaultCard(code, UiText.Get(prefix + ".Title"), UiText.Get(prefix + ".Symptom"),
            UiText.Get(prefix + ".Actions"), UiText.Get(prefix + ".Escalate"));
    });

    static readonly Regex StepSeparator = new(@"\r?\n|(?:^|\s+)\d+[.)、]?\s+", RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(50));

    internal sealed record FaultStep(int Number, string Text);
    internal sealed record FaultCard(string Code, string Title, string Symptom, string Actions, string Escalate)
    {
        public bool Critical => Code is "CP-STORAGE" or "CP-HEALTH";
        public FaultStep[] ActionSteps { get; } = StepSeparator.Split(Actions)
            .Select(step => step.Trim()).Where(step => step.Length != 0)
            .Select((step, index) => new FaultStep(index + 1, step)).ToArray();
    }
}

public partial class FaultQuickReferenceWindow : Window
{
    public FaultQuickReferenceWindow()
    {
        InitializeComponent();
        UiTypography.Apply(this);
        SearchBox.TextChanged += (_, _) => Filter();
        PropertyChangedEventManager.AddHandler(UiText.Current, LanguageChanged, "Item[]");
        Closed += (_, _) => PropertyChangedEventManager.RemoveHandler(UiText.Current, LanguageChanged, "Item[]");
        PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape) { args.Handled = true; Close(); } };
        Filter();
    }

    internal static void Open(Window owner)
    {
        var existing = owner.OwnedWindows.OfType<FaultQuickReferenceWindow>().FirstOrDefault();
        if (existing is null) new FaultQuickReferenceWindow { Owner = owner }.Show();
        else
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
        }
    }
    void LanguageChanged(object? sender, PropertyChangedEventArgs args) => Filter();
    void Filter()
    {
        var query = SearchBox.Text.Trim();
        var rows = FaultQuickReference.Read().Where(row => row.Code.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (row.Title + " " + row.Symptom + " " + row.Actions + " " + row.Escalate).Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        Cards.ItemsSource = rows;
        NoResults.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    void Close_Click(object sender, RoutedEventArgs args) => Close();
}


// Use the full row for the visible cards and keep each card at its measured height.
public sealed class FaultCardColumns : Panel
{
    const double Gap = 12;
    static int ColumnCount(double width) => width >= 1030 ? 3 : width >= 820 ? 2 : 1;

    protected override Size MeasureOverride(Size available)
    {
        var (width, height) = Layout(available.Width, measure: true);
        return new(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, measure: false);
        return finalSize;
    }

    (double Width, double Height) Layout(double width, bool measure)
    {
        var columns = ColumnCount(width);
        var top = 0d;
        for (var index = 0; index < InternalChildren.Count;)
        {
            var count = Math.Min(columns, InternalChildren.Count - index);
            var cardWidth = (width - (count - 1) * Gap) / count;
            var rowHeight = 0d;
            for (var column = 0; column < count; column++, index++)
            {
                var card = InternalChildren[index];
                if (measure) card.Measure(new Size(cardWidth, double.PositiveInfinity));
                else card.Arrange(new Rect(column * (cardWidth + Gap), top, cardWidth, card.DesiredSize.Height));
                rowHeight = Math.Max(rowHeight, card.DesiredSize.Height);
            }
            top += rowHeight + Gap;
        }
        return (width, Math.Max(0, top - Gap));
    }
}
