using System;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Threading.Tasks;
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

    private const string SessionsHost = "public-ubiservices.ubi.com";
    private const string SessionsPath = "/v3/profiles/sessions";

    private readonly UbisoftAuthentication _auth = App.GetService<UbisoftAuthentication>();
    private readonly ILogger _log = App.GetService<ILogger>();
    private CoreWebView2Environment? _environment;
    private WebView2? _loginWebView;
    private bool _sessionCaptured;

    public UbisoftLoginPage()
    {
        InitializeComponent();
    }

    internal static bool IsTrustedSessionResponse(string? uriText, string? method, int statusCode)
    {
        if (statusCode is < 200 or >= 300 ||
            !string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(uriText, UriKind.Absolute, out var uri))
            return false;

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               uri.IsDefaultPort &&
               string.IsNullOrEmpty(uri.UserInfo) &&
               string.Equals(uri.Host, SessionsHost, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.AbsolutePath, SessionsPath, StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task ClearProfileSessionDataAsync(CoreWebView2 coreWebView, ILogger log)
    {
        try
        {
            coreWebView.CookieManager.DeleteAllCookies();
            await coreWebView.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.Cookies | CoreWebView2BrowsingDataKinds.AllDomStorage);
        }
        catch (Exception ex)
        {
            log.Warning(ex, "Ubisoft: failed to clear WebView2 browsing data");
        }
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

            _environment = environment;
            await webView.EnsureCoreWebView2Async(environment);
            if (!ReferenceEquals(_loginWebView, webView))
                return;

            if (webView.CoreWebView2 is null)
            {
                _log.Error("UbisoftLoginPage: CoreWebView2 was null after initialization");
                return;
            }

            // Always start a fresh sign-in with an empty Ubisoft web profile so stale cookies from a
            // previous account cannot auto-redirect past POST /v3/profiles/sessions.
            await ClearProfileSessionDataAsync(webView.CoreWebView2, _log);
            if (!ReferenceEquals(_loginWebView, webView))
                return;

            webView.CoreWebView2.WebResourceResponseReceived += WebResourceResponseReceived;
            webView.CoreWebView2.NewWindowRequested += LoginNewWindowRequested;
            webView.Source = new Uri("https://connect.ubisoft.com/login?appId=" + UbisoftApi.AppId);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "UbisoftLoginPage: failed to initialize the login WebView");
        }
    }

    private async void LoginNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (_environment is null)
            return;

        var deferral = e.GetDeferral();
        e.Handled = true;
        try
        {
            var popup = await UbisoftStorePopupWindow.CreateAsync(_environment, _log, e.WindowFeatures);
            e.NewWindow = popup.CoreWebView2;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "UbisoftLoginPage: failed to open login popup");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void WebResourceResponseReceived(
        object? sender, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        if (_sessionCaptured)
            return;

        if (!IsTrustedSessionResponse(e.Request.Uri, e.Request.Method, e.Response.StatusCode))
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

            if (_sessionCaptured)
                return;

            _sessionCaptured = true;
            try
            {
                await _auth.SignInWithBrowserSession(json.RootElement.Clone());
            }
            catch
            {
                _sessionCaptured = false;
                throw;
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "UbisoftLoginPage: could not read the login response");
        }
    }

    public void CloseWebView()
    {
        UbisoftStorePopupWindow.CloseAll();
        if (_loginWebView is null)
            return;

        if (_loginWebView.CoreWebView2 is not null)
        {
            _loginWebView.CoreWebView2.WebResourceResponseReceived -= WebResourceResponseReceived;
            _loginWebView.CoreWebView2.NewWindowRequested -= LoginNewWindowRequested;
        }

        _loginWebView.Close();
        WebViewHost.Children.Remove(_loginWebView);
        _loginWebView = null;
        _environment = null;
    }
}
