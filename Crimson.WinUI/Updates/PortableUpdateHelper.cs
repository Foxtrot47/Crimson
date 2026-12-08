using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Crimson.Updates;

/// <summary>
/// Entry point of the update helper: <c>Crimson.exe --apply-update &lt;pid&gt; &lt;staged&gt; &lt;install&gt; restart|exit</c>, run
/// from the staged build. It waits for the old process and replaces the install folder; with <c>restart</c> it
/// then starts Crimson again. If it cannot, the previous build is restored, the staged update is dropped so it
/// is not retried at every launch, and the reason is left for the app to show.
/// </summary>
internal static class PortableUpdateHelper
{
    public const string Argument = "--apply-update";
    public const string RestartOption = "restart";
    public const string ExitOption = "exit";
    private const int MaxAttempts = 20;
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    public static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Crimson");

    /// <summary>Where updates are downloaded and staged. Debug test runs use their own folder so they never mix with real ones.</summary>
    public static readonly string WorkDirectory = DebugUpdateOverride.WorkDirectory ?? Path.Combine(DataDirectory, "updates");

    public static int Run(string parentId, string stagedDirectory, string installDirectory, string option)
    {
        var restart = option == RestartOption;
        var log = Path.Combine(DataDirectory, "logs", "update-helper.log");
        UpdateApplyLock? applyLock = null;
        string installExecutable;
        try
        {
            stagedDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagedDirectory));
            installDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            installExecutable = Path.Combine(installDirectory, UpdateArchive.EntryExecutable);
            var work = Path.GetDirectoryName(stagedDirectory) ?? string.Empty;
            if (!IsStagedDirectory(stagedDirectory, work) ||
                !File.Exists(Path.Combine(stagedDirectory, UpdateArchive.EntryExecutable)) ||
                !File.Exists(installExecutable) ||
                !int.TryParse(parentId, NumberStyles.None, CultureInfo.InvariantCulture, out var parent))
            {
                Write(log, "Refused update helper arguments.");
                return 2;
            }

            applyLock = UpdateApplyLock.Acquire(installDirectory);
            WaitForExit(parent);
            ApplyWithRetries(stagedDirectory, installDirectory, log);
            PendingUpdate.Clear(work);
            Write(log, $"Updated {installDirectory}.");
        }
        catch (Exception exception)
        {
            Write(log, $"Update failed: {exception}");
            RecordFailure(Path.Combine(DataDirectory, "update-failure.txt"), exception);
            PendingUpdate.Clear(Path.GetDirectoryName(stagedDirectory) ?? WorkDirectory);
            // The previous build was restored; keep the user's launcher running if they were restarting it.
            applyLock?.Dispose();
            if (restart) TryStart(Path.Combine(installDirectory, UpdateArchive.EntryExecutable), installDirectory);
            return 1;
        }

        // Let a waiting launch through before starting Crimson ourselves.
        applyLock?.Dispose();
        if (restart) TryStart(installExecutable, installDirectory);
        return 0;
    }

    /// <summary>The helper only trusts <c>%LOCALAPPDATA%\Crimson\updates[-debug]\staged</c>.</summary>
    private static bool IsStagedDirectory(string staged, string work) =>
        string.Equals(Path.GetFileName(staged), "staged", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetDirectoryName(work), DataDirectory, StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(work) is "updates" or "updates-debug";

    private static void WaitForExit(int processId)
    {
        try
        {
            using var parent = Process.GetProcessById(processId);
            if (!parent.WaitForExit(ParentExitTimeout))
                throw new TimeoutException("Crimson did not exit in time.");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Already gone, or the id now belongs to something we cannot inspect: either way it is not Crimson.
        }
    }

    private static void ApplyWithRetries(string staged, string install, string log)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                PortableUpdateApplier.Apply(staged, install);
                return;
            }
            catch (Exception exception) when (attempt < MaxAttempts && exception is IOException or UnauthorizedAccessException)
            {
                // Just-exited processes can hold files for a moment; Apply restores everything before it throws.
                Write(log, $"Attempt {attempt} failed: {exception.Message}");
                Thread.Sleep(RetryDelay);
            }
        }
    }

    private static void TryStart(string executable, string workingDirectory)
    {
        try
        {
            _ = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = workingDirectory });
        }
        catch (Exception)
        {
            // Nothing more the helper can do; the user can start Crimson manually.
        }
    }

    private static void RecordFailure(string path, Exception exception)
    {
        try { File.WriteAllText(path, exception.Message); }
        catch (Exception) { }
    }

    private static void Write(string path, string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (Exception) { }
    }
}
