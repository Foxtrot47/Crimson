using System;
using System.Diagnostics;
using System.IO;
using Crimson.Core;
using Crimson.WinUI.Core;

namespace Crimson.Updates;

/// <summary>
/// Updates an unpackaged install by starting the new build's own executable as a short-lived helper.
/// The helper outlives this process, waits for it to exit and swaps the files, so nothing in the install
/// folder is locked while it is replaced.
/// </summary>
internal sealed class WindowsPortableUpdateInstaller : IUpdateInstaller
{
    private readonly Lazy<UpdateSupport> _support;

    public WindowsPortableUpdateInstaller(IInstallPermissionChecker permissions)
    {
        _support = new Lazy<UpdateSupport>(() =>
        {
            if (GameShortcutManager.IsPackaged()) return UpdateSupport.Packaged;
            return permissions.Check(InstallDirectory).CanWrite ? UpdateSupport.Supported : UpdateSupport.FolderNotWritable;
        });
    }

    public static string InstallDirectory { get; } =
        DebugUpdateOverride.InstallDirectory ?? Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public UpdateSupport Support => _support.Value;

    /// <summary>
    /// At startup: when an earlier session left a verified newer build behind (it was never installed because
    /// Crimson was killed, restarted by Windows or by a language change), install it before showing anything.
    /// Returns true when the helper took over and this process must exit.
    /// </summary>
    public static bool TryApplyPending()
    {
        try
        {
            if (GameShortcutManager.IsPackaged()) return false;
            var staged = PendingUpdate.Find(
                PortableUpdateHelper.WorkDirectory, ReleaseVersion.FromAssembly(typeof(WindowsPortableUpdateInstaller).Assembly));
            if (staged is null) return false;
            var installer = new WindowsPortableUpdateInstaller(new Crimson.Utils.FileSystemInstallPermissionChecker());
            if (installer.Support != UpdateSupport.Supported) return false;
            // One attempt only: if the helper cannot run, the next launch must start Crimson normally.
            PendingUpdate.Clear(PortableUpdateHelper.WorkDirectory);
            installer.Launch(staged, restart: true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Launch(string stagedDirectory, bool restart)
    {
        var helper = Path.Combine(stagedDirectory, UpdateArchive.EntryExecutable);
        var start = new ProcessStartInfo(helper)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = stagedDirectory
        };
        start.ArgumentList.Add(PortableUpdateHelper.Argument);
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(stagedDirectory);
        start.ArgumentList.Add(InstallDirectory);
        start.ArgumentList.Add(restart ? PortableUpdateHelper.RestartOption : PortableUpdateHelper.ExitOption);
        _ = Process.Start(start) ?? throw new InvalidOperationException("The update helper did not start.");
    }
}
