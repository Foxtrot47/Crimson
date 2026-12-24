using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Crimson.Avalonia.Services;
using Crimson.Core;
using Crimson.Providers.Ubisoft;
using Crimson.Resources;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Avalonia.Stores;

public sealed class UbisoftStoreView : UserControl, IStoreView
{
    private readonly UbisoftAuthentication _auth = CrimsonServices.Get<UbisoftAuthentication>();
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private readonly StoreWebSession _session;
    private CoreWebView2? _core;
    private Uri? _target;
    private bool _ready;

    public UbisoftStoreView()
    {
        Browser = new StoreBrowser { Title = UiStrings.TheUbisoftStoreCouldNotBeOpened, IsLoading = true };
        Content = Browser;
        _session = new StoreWebSession(UbisoftLauncherProvider.ProviderId, UiStrings.UbisoftStore,
            UbisoftStoreWebScript.Script, _log);
        EmbeddedWebView.UseProfile(Browser.WebView, UbisoftLauncherProvider.ProviderId);
        Browser.WebView.AdapterCreated += OnAdapterCreated;
        Browser.WebView.NavigationStarted += (_, _) => Browser.IsLoading = true;
        Browser.WebView.NavigationCompleted += OnNavigationCompleted;
        _auth.StatusChanged += OnAuthStatusChanged;
    }

    public StoreBrowser Browser { get; }

    public void Open(Uri uri)
    {
        if (!UbisoftStorePolicy.IsAllowedStoreUri(uri)) return;
        _target = uri;
        if (_ready) Browser.Navigate(uri);
    }

    public void Close()
    {
        _auth.StatusChanged -= OnAuthStatusChanged;
        // A purchase cannot be told apart from other navigation on this storefront; one extra ownership
        // check on the way out beats a stale library.
        CrimsonServices.Get<UbisoftLibrary>().InvalidateCache();
        _session.ClosePopups();
        if (_core is not null) _session.Detach(_core);
        _core = null;
    }

    private async void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        try
        {
            _core = EmbeddedWebView.GetCore(e);
            if (_auth.AuthenticationStatus != AuthenticationStatus.LoggedIn)
                await ClearSessionDataAsync(_core);
            if (_core is null) return;
            await _session.AttachAsync(_core);
            if (_core is null) return;
            _ready = true;
            if (_target is not null) Browser.Navigate(_target);
        }
        catch (Exception exception)
        {
            _log.Error(exception, "UbisoftStoreView: failed to initialise the store page");
            Browser.ShowError(UiStrings.CheckYourConnectionAndWebView2RuntimeThenTryAgain);
        }
    }

    /// <summary>The web session belongs to the account Crimson was connected to, so it goes when that does.</summary>
    private async Task ClearSessionDataAsync(CoreWebView2 core)
    {
        try
        {
            core.CookieManager.DeleteAllCookies();
            await core.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.Cookies | CoreWebView2BrowsingDataKinds.AllDomStorage);
        }
        catch (Exception exception)
        {
            _log.Warning(exception, "UbisoftStoreView: failed to clear the browser session");
        }
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        Browser.IsLoading = false;
        if (e.IsSuccess) return;

        _log.Warning("UbisoftStoreView: navigation failed");
        Browser.ShowError(UiStrings.TheUbisoftStoreDidNotFinishLoadingTryAgain);
    }

    private void OnAuthStatusChanged(AuthenticationStatus status)
    {
        if (status != AuthenticationStatus.LoggedOut) return;
        Dispatcher.UIThread.Post(async () =>
        {
            if (_core is not { } core) return;
            _session.ClosePopups();
            await ClearSessionDataAsync(core);
            if (_core is not null) Browser.WebView.Refresh();
        });
    }
}
