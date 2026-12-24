using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Avalonia.Stores;

/// <summary>
/// What a store's page and every window it opens share: the document-start script, launcher links and popups.
/// A page keeps talking to its opener, so a popup must become the requested window itself, not a second browser
/// at the same address.
/// </summary>
internal sealed class StoreWebSession(string providerId, string title, string script, ILogger log)
{
    private readonly List<StorePopupWindow> _popups = [];

    public string ProviderId => providerId;
    public string Title => title;

    /// <summary>Told about every page and frame address before it loads.</summary>
    public Action<string>? Navigating { get; init; }

    /// <summary>Whether an address is meant for the store's own launcher, which <see cref="OpenLauncherLink"/> stands in for.</summary>
    public Func<string, bool> IsLauncherLink { get; init; } = _ => false;
    public Func<string, Task> OpenLauncherLink { get; init; } = _ => Task.CompletedTask;

    public async Task AttachAsync(CoreWebView2 core)
    {
        core.NavigationStarting += OnNavigationStarting;
        core.FrameNavigationStarting += OnFrameNavigationStarting;
        core.DownloadStarting += OnDownloadStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
    }

    public void Detach(CoreWebView2 core)
    {
        core.NavigationStarting -= OnNavigationStarting;
        core.FrameNavigationStarting -= OnFrameNavigationStarting;
        core.DownloadStarting -= OnDownloadStarting;
        core.NewWindowRequested -= OnNewWindowRequested;
    }

    public void ClosePopups()
    {
        foreach (var popup in _popups.ToArray())
            popup.Close();
    }

    private async void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        Navigating?.Invoke(e.Uri);
        if (!IsLauncherLink(e.Uri)) return;
        e.Cancel = true;
        await OpenLauncherLink(e.Uri);
    }

    private void OnFrameNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e) =>
        Navigating?.Invoke(e.Uri);

    private async void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        var uri = e.DownloadOperation.Uri;
        if (!IsLauncherLink(uri)) return;
        e.Cancel = true;
        await OpenLauncherLink(uri);
    }

    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (IsLauncherLink(e.Uri))
        {
            await OpenLauncherLink(e.Uri);
            return;
        }

        var deferral = e.GetDeferral();
        var popup = new StorePopupWindow(this, e.WindowFeatures);
        _popups.Add(popup);
        popup.Closed += (_, _) => _popups.Remove(popup);
        try
        {
            popup.Show();
            e.NewWindow = await popup.Ready;
        }
        catch (Exception exception)
        {
            log.Error(exception, "{ProviderId}: failed to open an embedded popup", providerId);
            popup.Close();
        }
        finally
        {
            deferral.Complete();
        }
    }
}
