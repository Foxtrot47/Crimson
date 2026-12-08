using System;
using System.IO;
using Crimson.Core;

namespace Crimson.Updates;

/// <summary>
/// Debug builds only: <c>CRIMSON_UPDATE_API=http://127.0.0.1:8099</c> points the updater at the local fake release
/// server (<c>scripts/fake-update-server.py</c>). Installs then go into a scratch folder, never the folder the
/// app runs from, so a test update cannot overwrite the build under test. Release builds compile all of this out.
/// </summary>
internal static class DebugUpdateOverride
{
#if DEBUG
    private const string ApiVariable = "CRIMSON_UPDATE_API";
    private const string InstallDirectoryVariable = "CRIMSON_UPDATE_INSTALL_DIR";

    public static Uri? ApiBase { get; } = ReadApiBase();

    public static bool IsActive => ApiBase is not null;

    /// <summary>Test runs stage updates here, apart from the real <c>updates</c> folder.</summary>
    public static string? WorkDirectory { get; } = ApiBase is null
        ? null
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Crimson", "updates-debug");

    /// <summary>The folder updates are installed into: <c>CRIMSON_UPDATE_INSTALL_DIR</c> or a temp sandbox.</summary>
    public static string? InstallDirectory { get; } = ReadInstallDirectory();

    /// <summary>Makes the next automatic check run now instead of waiting out the daily limit.</summary>
    public static void ForceNextCheck(SettingsManager settings)
    {
        if (IsActive) settings.LastUpdateCheck = null;
    }

    private static Uri? ReadApiBase()
    {
        if (!Uri.TryCreate(Environment.GetEnvironmentVariable(ApiVariable), UriKind.Absolute, out var uri) ||
            !uri.IsLoopback || uri.Scheme is not ("http" or "https")) return null;
        UpdateTrust.AllowLoopback = true;
        return uri;
    }

    private static string? ReadInstallDirectory()
    {
        if (ApiBase is null) return null;
        var directory = Environment.GetEnvironmentVariable(InstallDirectoryVariable);
        if (string.IsNullOrWhiteSpace(directory)) directory = Path.Combine(Path.GetTempPath(), "crimson-update-sandbox");
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        Directory.CreateDirectory(directory);
        // The helper insists on an existing Crimson.exe in the folder it updates.
        var executable = Path.Combine(directory, UpdateArchive.EntryExecutable);
        if (!File.Exists(executable)) File.WriteAllBytes(executable, []);
        return directory;
    }
#else
    public static Uri? ApiBase => null;
    public static bool IsActive => false;
    public static string? InstallDirectory => null;
    public static string? WorkDirectory => null;
    public static void ForceNextCheck(SettingsManager settings) { }
#endif
}
