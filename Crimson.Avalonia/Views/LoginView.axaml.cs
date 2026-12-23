using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
using Crimson.Avalonia.Services;
using Crimson.Core;
using Serilog;

namespace Crimson.Avalonia.Views;

public partial class LoginView : UserControl
{
    private const string EpicGamesLauncherVersion = "11.0.1-14907503+++Portal+Release-Live";

    // NativeWebView exposes the JS -> native bridge as invokeCSharpAction. The Epic page expects
    // window.chrome.webview.postMessage, so define that alias before the user can sign in.
    private const string BridgeScript = """
        window.chrome = window.chrome || {};
        window.chrome.webview = window.chrome.webview || {};
        window.chrome.webview.postMessage = function (data) {
            invokeCSharpAction(String(data));
        };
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
    private readonly EpicLoginMessageGate _loginMessageGate = new();
    private bool _started;

    public LoginView()
    {
        InitializeComponent();
        WebView.EnvironmentRequested += OnEnvironmentRequested;
        WebView.NavigationCompleted += OnNavigationCompleted;
        WebView.WebMessageReceived += OnWebMessageReceived;
    }

    public async Task StartSignInAsync()
    {
        if (!_started)
        {
            _started = true;
            await ClearCookiesAsync();
        }

        WebView.Source = LoginUri;
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        if (e is WindowsWebView2EnvironmentRequestedEventArgs windows)
        {
            windows.UserDataFolder = AppPaths.WebViewData;
            windows.AdditionalBrowserArguments =
                $"--user-agent=\"{EpicGamesLauncherVersion}\"";
        }
    }

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess) return;

        try
        {
            await WebView.InvokeScript(BridgeScript);
        }
        catch (Exception exception)
        {
            _log.Warning("LoginView: could not install the Epic bridge: {ErrorType}", exception.GetType().Name);
        }
    }

    private async void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (!_loginMessageGate.TryAccept(WebView.Source?.ToString(), e.Body, out var exchangeCode))
        {
            _log.Warning("LoginView: rejected an invalid or replayed message");
            return;
        }

        await _authManager.DoExchangeLogin(exchangeCode);
    }

    private async Task ClearCookiesAsync()
    {
        var manager = WebView.TryGetCookieManager();
        if (manager is null) return;

        foreach (var cookie in await manager.GetCookiesAsync())
            manager.DeleteCookie(cookie);
    }
}
