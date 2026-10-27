using System;
using System.IO;

namespace Crimson.Avalonia.Services;

public static class AppPaths
{
    public static string AppData { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Crimson");

    public static string Logs => Path.Combine(AppData, "logs");

    public static string WebViewData => Path.Combine(AppData, "webview2");
}
