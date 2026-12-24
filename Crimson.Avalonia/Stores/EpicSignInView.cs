using System;
using Avalonia.Controls;
using Avalonia.Threading;
using Crimson.Avalonia.Services;
using Crimson.Core;
using Crimson.Providers.Epic;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Avalonia.Stores;

/// <summary>Signs in through Epic's hosted login page, which hands the launcher an exchange code.</summary>
public sealed class EpicSignInView : UserControl, IStoreSignInView
{
    private const string EpicGamesLauncherVersion = "11.0.1-14907503+++Portal+Release-Live";

    // The page only offers the exchange code to a browser that exposes the launcher's own bridge.
    private const string BridgeScript = """
        window.ue = {
            signinprompt: {
                requestexchangecodesignin: function (exchangeCode) {
                    window.chrome.webview.postMessage(
                        JSON.stringify({ type: 'set_exchange_code', code: exchangeCode }));
                }
            },
            common: {
                launchexternalurl: function (url) {
                    window.open(url, '_blank');
                }
            }
        };
        """;

    private static readonly Uri LoginUri = new("https://www.epicgames.com/id/login");

    private readonly EpicAuthManager _authManager = CrimsonServices.Get<EpicAuthManager>();
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private readonly NativeWebView _webView = new();
    private readonly EpicLoginMessageGate _loginMessageGate = new();
    private CoreWebView2? _core;

    public EpicSignInView()
    {
        EmbeddedWebView.UseProfile(_webView, EpicLauncherProvider.ProviderId);
        _webView.AdapterCreated += OnAdapterCreated;
        Content = _webView;
    }

    public double? PreferredHeight => 620;

    public void Stop()
    {
        if (_core is not null) _core.WebMessageReceived -= OnWebMessageReceived;
        _core = null;
        Content = null;
    }

    private async void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        try
        {
            _core = EmbeddedWebView.GetCore(e);
            _core.Settings.UserAgent = $"EpicGamesLauncher/{EpicGamesLauncherVersion}";
            _core.CookieManager.DeleteAllCookies();
            await _core.AddScriptToExecuteOnDocumentCreatedAsync(BridgeScript);
            if (_core is null) return;
            _core.WebMessageReceived += OnWebMessageReceived;
            _webView.Source = LoginUri;
        }
        catch (Exception exception)
        {
            _log.Error(exception, "EpicSignInView: failed to initialise the login page");
        }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!_loginMessageGate.TryAccept(e.Source, e.TryGetWebMessageAsString(), out var exchangeCode))
        {
            _log.Warning("EpicSignInView: rejected an invalid or replayed message");
            return;
        }

        await _authManager.DoExchangeLogin(exchangeCode);
        if (_authManager.AuthenticationStatus != AuthenticationStatus.LoginFailed) return;

        // The page believes it is done; start it over so the person can try again.
        Dispatcher.UIThread.Post(() =>
        {
            if (_core is not null) _webView.Navigate(LoginUri);
        });
    }
}
