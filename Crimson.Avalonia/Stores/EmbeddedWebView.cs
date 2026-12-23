using System;
using Avalonia.Controls;
using Avalonia.Platform;
using Crimson.Avalonia.Services;
using Microsoft.Web.WebView2.Core;

namespace Crimson.Avalonia.Stores;

/// <summary>
/// Reaches the WebView2 behind a <see cref="NativeWebView"/> for what the cross-platform control does not
/// expose: document-start scripts, browsing data and real popup windows.
/// </summary>
internal static class EmbeddedWebView
{
    public static void UseProfile(NativeWebView webView, string providerId) =>
        webView.EnvironmentRequested += (_, e) =>
        {
            if (e is WindowsWebView2EnvironmentRequestedEventArgs windows)
                windows.UserDataFolder = AppPaths.WebViewData(providerId);
        };

    public static CoreWebView2 GetCore(WebViewAdapterEventArgs e) =>
        e.TryGetPlatformHandle() is IWindowsWebView2PlatformHandle handle
            ? CoreWebView2.CreateFromComICoreWebView2(handle.CoreWebView2)
            : throw new PlatformNotSupportedException("The embedded browser is not WebView2.");
}
