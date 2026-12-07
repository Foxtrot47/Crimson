using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Crimson.Providers;
using Crimson.Utils;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Serilog;

namespace Crimson.Providers.Ubisoft;

/// <summary>
/// Signs in through Ubisoft's own hosted login page instead of a native email/password form: 2FA,
/// CAPTCHA, "forgot password" and account creation are Ubisoft's page, not reimplemented here. The
/// page's own sign-in call is <c>POST /v3/profiles/sessions</c>, the same endpoint and response shape
/// Crimson's native sign-in already parses, so the resulting ticket works for every other Ubisoft call
/// without a separate exchange. Sharing this page's WebView2 profile with <see cref="UbisoftStorePage"/>
/// (same provider ID, same profile folder) is what later lets the embedded store open already signed in.
/// </summary>
public sealed partial class UbisoftLoginPage : Page, ILauncherSignInView
{
    public FrameworkElement Element => this;
    public void InitializeSignIn() => InitWebView();
    public void CloseSignIn() => CloseWebView();

    private readonly UbisoftAuthentication _auth = App.GetService<UbisoftAuthentication>();
    private readonly ILogger _log = App.GetService<ILogger>();
    private WebView2? _loginWebView;
    private bool _sessionCaptured;

    public UbisoftLoginPage()
    {
        InitializeComponent();
    }

    public async void InitWebView()
    {
        try
        {
            CloseWebView();
            _sessionCaptured = false;

            var webView = new WebView2();
            WebViewHost.Children.Add(webView);
            _loginWebView = webView;

            await WebViewEnvironmentFactory.WaitForLoadedAsync(webView);
            if (!ReferenceEquals(_loginWebView, webView))
                return;

            var environment = await WebViewEnvironmentFactory.CreateAsync(UbisoftLauncherProvider.ProviderId);
            if (!ReferenceEquals(_loginWebView, webView))
                return;

            await webView.EnsureCoreWebView2Async(environment);
            if (!ReferenceEquals(_loginWebView, webView))
                return;

            if (webView.CoreWebView2 is null)
            {
                _log.Error("UbisoftLoginPage: CoreWebView2 was null after initialization");
                return;
            }

            webView.CoreWebView2.WebResourceResponseReceived += WebResourceResponseReceived;
            webView.Source = new Uri("https://connect.ubisoft.com/login?appId=" + UbisoftApi.AppId);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "UbisoftLoginPage: failed to initialize the login WebView");
        }
    }

    private async void WebResourceResponseReceived(
        object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        if (_sessionCaptured)
            return;

        if (!e.Request.Uri.Contains("/v3/profiles/sessions", StringComparison.OrdinalIgnoreCase) ||
            !e.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            using var stream = (await e.Response.GetContentAsync()).AsStreamForRead();
            using var reader = new StreamReader(stream);
            var body = await reader.ReadToEndAsync();
            using var json = JsonDocument.Parse(body);
            // A 2FA challenge or an error answers the same path without a ticket; only a completed
            // sign-in carries one, and only then is there a session to adopt.
            if (!json.RootElement.TryGetProperty("ticket", out _))
                return;

            _sessionCaptured = true;
            await _auth.SignInWithBrowserSession(json.RootElement.Clone());
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "UbisoftLoginPage: could not read the login response");
        }
    }

    public void CloseWebView()
    {
        if (_loginWebView is null)
            return;

        if (_loginWebView.CoreWebView2 is not null)
            _loginWebView.CoreWebView2.WebResourceResponseReceived -= WebResourceResponseReceived;

        _loginWebView.Close();
        WebViewHost.Children.Remove(_loginWebView);
        _loginWebView = null;
    }
}
