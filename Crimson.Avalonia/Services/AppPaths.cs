using System;
using System.IO;
using Crimson.Providers;

namespace Crimson.Avalonia.Services;

public static class AppPaths
{
    public static string AppData { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Crimson");

    public static string Logs => Path.Combine(AppData, "logs");

    /// <summary>Each store keeps its own browser profile, shared by its sign-in and store pages.</summary>
    public static string WebViewData(string providerId) =>
        Path.Combine(ProviderDataPaths.ForProvider(AppData, providerId), "webview2");
}
