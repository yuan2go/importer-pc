using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Platform;

namespace Ipc.Application.Sportmaster.Desktop;

sealed class ManagementEditRenewal(ParcelViewModel model, IWorkstationAdministration authority, Func<bool> ownsGrant)
{
    bool renewing;
    DateTimeOffset retryAfter;

    public void Observe(UIElement editor)
    {
        editor.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is TextBox { IsKeyboardFocusWithin: true, IsReadOnly: false }) OnActivity();
        }), true);
        editor.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is ComboBox { IsKeyboardFocusWithin: true }) OnActivity();
        }), true);
        editor.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, _) => OnActivity()), true);
    }

    void OnActivity()
    => UiAsyncGuard.Run(async () =>
    {
        var now = DateTimeOffset.UtcNow;
        if (renewing || now < retryAfter || !ownsGrant() || model.ManagementStatus.ExpiresAt is not { } expires ||
            expires <= now || expires - now > LocalManagementMode.DefaultSessionLifetime - TimeSpan.FromMinutes(10))
            return;

        renewing = true;
        try { await RenewAsync(); }
        catch (Exception error)
        {
            retryAfter = DateTimeOffset.UtcNow.AddMinutes(1);
            Trace.TraceWarning("Management renewal during editing: {0}", error.GetType().Name);
        }
        finally { renewing = false; }
    }, nameof(OnActivity));

    public async Task RenewAsync()
    {
        if (!ownsGrant()) throw new UnauthorizedAccessException(UiText.Get("Settings.GrantRecheck"));
        await model.ServiceAsync(authority.RenewManagementModeAsync);
        await model.RefreshManagementModeAsync();
    }
}
