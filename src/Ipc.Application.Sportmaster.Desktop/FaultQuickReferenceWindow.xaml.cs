using System.Windows;
using System.Windows.Input;
using System.ComponentModel;
using Ipc.Presentation.Wpf;

namespace Ipc.Application.Sportmaster.Desktop;

public static class FaultQuickReference
{
    public static IReadOnlyList<string> Codes { get; } = Array.AsReadOnly(new[] { "CP-UNKNOWN", "CP-CONFIG", "CP-RESTORE", "CP-STORAGE", "CP-HEALTH" });

    internal static IEnumerable<FaultCard> Read() => Codes.Select(code =>
    {
        var prefix = "Field.Fault." + code[3..];
        return new FaultCard(code, UiText.Get(prefix + ".Title"), UiText.Get(prefix + ".Symptom"),
            UiText.Get(prefix + ".Actions"), UiText.Format("Field.FaultEscalate", UiText.Get(prefix + ".Escalate")));
    });

    internal sealed record FaultCard(string Code, string Title, string Symptom, string Actions, string Escalate);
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
