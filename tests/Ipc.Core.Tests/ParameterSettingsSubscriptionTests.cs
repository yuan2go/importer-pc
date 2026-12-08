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
