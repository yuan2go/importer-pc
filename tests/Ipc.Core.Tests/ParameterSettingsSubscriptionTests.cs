using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Platform;
using Ipc.Presentation.Wpf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class ParameterSettingsSubscriptionTests : CoreRegression
{
    static void VerifyEditCoalescing(ParameterSettingsControl editor, ParameterEditorModel model)
    {
        var track = typeof(ParameterSettingsControl).GetMethod("TrackEdits", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var text = new TextBox();
        var slider = new Slider();
        var password = new PasswordBox();
        foreach (var input in new Control[] { text, slider, password }) track.Invoke(editor, [input]);
        void Drain() => editor.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        Drain();
        var validations = 0;
        model.Issues.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) validations++;
        };
        for (var i = 1; i <= 8; i++)
        {
            text.Text += "x";
            slider.Value = i;
            password.Password += "z";
        }
        Drain();
        Assert.AreEqual(1, validations);
        text.Text = "blur";
        text.RaiseEvent(new System.Windows.Input.KeyboardFocusChangedEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, 0, text, slider)
        { RoutedEvent = System.Windows.Input.Keyboard.LostKeyboardFocusEvent });
        Assert.AreEqual(2, validations);
        Drain();
        Assert.AreEqual(2, validations);
        text.Text = "save";
        model.ValidateFields();
        Drain();
        Assert.AreEqual(3, validations, "Full save validation supersedes the queued edit.");
    }

    [STATestMethod]
    public void LanguageSwitchUpdatesOnlyTheCurrentLoadedForm()
    {
        var config = Wire.Decode<ParcelConfiguration>(File.ReadAllText(Path.Combine(RepositoryRoot(),
            "tests", "Ipc.Application.Verification", "sportmaster.synthetic.json")));
        var draft = new StartupConfigurationDraft(config, new([], []));
        var model = draft.CreateParameterEditor((_, _) => throw new InvalidOperationException("Fixture never calls preview"));
        var application = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var theme = new ResourceDictionary { Source = new Uri("/Ipc.Presentation.Wpf;component/Themes/Workstation.xaml", UriKind.Relative) };
        var userRoot = typeof(PresentationPreferences).GetField("UserRootForVerification", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousRoot = userRoot.GetValue(null);
        var fixtureRoot = Path.Combine(Path.GetTempPath(), "ipc-form-" + Guid.NewGuid().ToString("N"));
        ParameterSettingsControl? editor = null;
        var manager = new WorkstationLocalizationManager();
        var originalLanguage = UiText.Language;
        var originalCulture = CultureInfo.CurrentUICulture;

        ComboBox Selector()
        {
            Assert.IsTrue(editor!.NavigateTo(nameof(draft.Policy.WorkstationPage)));
            return Descendants(editor).OfType<ComboBox>().Single(c => AutomationProperties.GetAutomationId(c) == "Technical.WorkstationPage");
        }

        try
        {
            application.Resources.MergedDictionaries.Add(theme);
            userRoot.SetValue(null, (Func<string>)(() => fixtureRoot));
            editor = new ParameterSettingsControl { Audience = SmParameterAudience.Technical, Model = model };
            manager.Apply(editor.Resources, "zh-CN");
            VerifyEditCoalescing(editor, model);
            var former = Selector();
            var formerItems = former.ItemsSource;
            editor.Audience = SmParameterAudience.Complete;
            editor.Audience = SmParameterAudience.Technical;
            var active = Selector();
            var activeItems = active.ItemsSource;

            manager.Apply(editor.Resources, "en-US");
            Assert.AreSame(formerItems, former.ItemsSource);
            Assert.AreNotSame(activeItems, active.ItemsSource);

            draft.Policy.WorkstationPage = "tote-station";
            editor.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
            var detachedItems = active.ItemsSource;
            manager.Apply(editor.Resources, "ru-RU");
            Assert.AreSame(detachedItems, active.ItemsSource);
            var reserve = draft.Policy.MinimumFreeMiB;
            var zone = draft.Policy.CleanupTimeZoneId;
            draft.Policy.MinimumFreeMiB = "-1";
            draft.Policy.CleanupTimeZoneId = "missing/timezone";
            model.ValidateFields();
            Assert.AreEqual(UiText.Get("DraftError.FreeSpace"), model.Issues.First(x => x.Path == nameof(draft.Policy.MinimumFreeMiB)).Message);
            Assert.AreEqual(UiText.Get("DraftError.TimeZone"), model.Issues.First(x => x.Path == nameof(draft.Policy.CleanupTimeZoneId)).Message);
            draft.Policy.MinimumFreeMiB = reserve;
            draft.Policy.CleanupTimeZoneId = zone;

            editor.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            var reloaded = Selector();
            Assert.AreNotSame(active, reloaded);
            Assert.AreEqual("tote-station", reloaded.SelectedValue);
            manager.Apply(editor.Resources, "zh-CN");
            Assert.AreSame(detachedItems, active.ItemsSource);
            Assert.AreEqual("tote-station", draft.Policy.WorkstationPage);
        }
        finally
        {
            userRoot.SetValue(null, previousRoot);
            if (editor is not null)
            {
                editor.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
                manager.Apply(editor.Resources, originalLanguage);
            }
            CultureInfo.CurrentUICulture = originalCulture;
            application.Resources.MergedDictionaries.Remove(theme);
        }
    }

    static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        yield return parent;
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            foreach (var descendant in Descendants(child))
                yield return descendant;
    }
}
