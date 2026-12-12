using System.ComponentModel;
using System.Windows;

namespace Ipc.Application.ParcelFlow.Desktop;

public sealed partial class ParameterSettingsControl
{
    readonly SubscriptionScope subscriptions = new();

    void ResumeForm(object sender, RoutedEventArgs e)
    {
        if (sender != (inlineStation?.Station ?? (FrameworkElement)this) || subscriptions.Active) return;
        var checkedBeforeUnload = checkedPages.Select(page => (page.Category, page.Title)).ToHashSet();
        var revision = editRevision;
        subscriptions.Active = true;
        Render();
        if (editRevision != revision || checkedBeforeUnload.Count == 0) return;
        checkedPages.UnionWith(pages.Where(page => checkedBeforeUnload.Contains((page.Category, page.Title))));
        RefreshStepBar();
    }

    void SuspendForm(object sender, RoutedEventArgs e)
    {
        if (sender != (inlineStation?.Station ?? (FrameworkElement)this)) return;
        CancelValidation();
        navigationGeneration++;
        subscriptions.Active = false;
        subscriptions.Clear();
        runtimeUpdates.Clear();
    }

    void WatchProviders(ParameterEditorModel model)
    {
        foreach (var draft in model.Readers.Concat(model.Components))
            subscriptions.Watch(draft, (_, e) => { if (e.PropertyName == nameof(CapabilityDraft.Provider)) Render(); });
    }

    sealed class SubscriptionScope
    {
        readonly List<Action> detach = [];
        public bool Active { get; set; } = true;

        public void Watch(INotifyPropertyChanged source, PropertyChangedEventHandler handler)
        {
            if (!Active) return;
            source.PropertyChanged += handler;
            detach.Add(() => source.PropertyChanged -= handler);
        }

        public void WatchValidation(ParameterEditorModel model, EventHandler handler)
        {
            if (!Active) return;
            model.ValidationChanged += handler;
            detach.Add(() => model.ValidationChanged -= handler);
        }

        public void WatchLanguage(Action refresh)
        {
            if (!Active) return;
            EventHandler<PropertyChangedEventArgs> handler = (_, _) => refresh();
            PropertyChangedEventManager.AddHandler(UiText.Current, handler, "Item[]");
            detach.Add(() => PropertyChangedEventManager.RemoveHandler(UiText.Current, handler, "Item[]"));
        }

        public void Clear()
        {
            foreach (var remove in detach) remove();
            detach.Clear();
        }
    }
}
