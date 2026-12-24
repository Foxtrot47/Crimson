using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Crimson.Resources;
using Microsoft.Win32;

namespace Crimson.Providers.Ea;

public sealed class EaInstallPlatform(ElevationNotice elevation) : IEaInstallPlatform
{
    public Task<IReadOnlyList<string>> FindInstallFolders(CancellationToken ct) => Task.Run<IReadOnlyList<string>>(() =>
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var uninstall = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            foreach (var name in uninstall?.GetSubKeyNames() ?? [])
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var game = uninstall!.OpenSubKey(name);
                    if (game?.GetValue("Publisher") is string publisher &&
                        publisher.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase) &&
                        game.GetValue("InstallLocation") is string folder && Path.IsPathFullyQualified(folder) && Directory.Exists(folder))
                        folders.Add(Path.GetFullPath(folder));
                }
                catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
            }
        }
        return folders.ToArray();
    }, ct);

    public async Task RunTouchup(EaManifest manifest, EaInstalledGame installed, ActionType action, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(manifest.Touchup.FilePath)) return;
        var file = EaPaths.Resolve(installed.InstallPath, manifest.Touchup.FilePath.TrimStart('/', '\\'));
        if (!File.Exists(file) || !Path.GetFileName(file).Equals("Touchup.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The EA touchup executable is missing or unsupported.");
        using var fileLock = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        await RequireEaSignature(file, ct);
        var arguments = TouchupArguments(manifest, installed, action);
        ct.ThrowIfCancellationRequested();
        using var process = await StartTouchup(file, arguments, installed.InstallPath, ct)
            ?? throw new EaOperationException(new OperationFailure(OperationFailureKind.Permission, "ea_setup_pending",
                UiStrings.EaElevationRequired, UiStrings.RetryTheRepairIfItFailsAgainReportTheProblem, true));
        // Do not cancel a signed installer halfway through its registry/prerequisite updates.
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("The EA touchup installer failed.");
    }

    private static async Task RequireEaSignature(string file, CancellationToken ct)
    {
        var trusted = await EaWindows.PowerShell("""
            $ErrorActionPreference = 'Stop'
            $signature = Get-AuthenticodeSignature -LiteralPath $env:CRIMSON_EA_FILE
            if ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.Subject -match 'O="?Electronic Arts') { 'valid' }
            """, ct, file);
        if (trusted != "valid") throw new InvalidDataException("The EA touchup signature did not verify.");
    }

    private static string TouchupArguments(EaManifest manifest, EaInstalledGame installed, ActionType action)
    {
        var template = action switch
        {
            ActionType.Update => manifest.Touchup.UpdateArguments,
            ActionType.Repair => manifest.Touchup.RepairArguments,
            _ => manifest.Touchup.InstallArguments
        };
        if (string.IsNullOrEmpty(template)) template = manifest.Touchup.InstallArguments;
        var arguments = template.Replace("{locale}", manifest.ResolveLocale(installed.Locale), StringComparison.Ordinal)
            .Replace("{installLocation}", installed.InstallPath, StringComparison.Ordinal);
        if (arguments.Contains('{') || arguments.Contains('}')) throw new InvalidDataException("Unsupported EA touchup arguments.");
        return arguments;
    }

    /// <summary>Null when the installer needs elevation and the user declined it or it could not start.</summary>
    private async Task<Process?> StartTouchup(string file, string arguments, string folder, CancellationToken ct)
    {
        try { return Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, WorkingDirectory = folder }); }
        catch (Win32Exception error) when (error.NativeErrorCode == 740)
        {
            return await StartElevated(file, arguments, folder, ct);
        }
    }

    private async Task<Process?> StartElevated(string file, string arguments, string folder, CancellationToken ct)
    {
        Process? process = null;
        await elevation.RunAsync(new[] { UiStrings.EaElevationRequired }, () =>
        {
            try
            {
                process = Process.Start(new ProcessStartInfo(file, arguments)
                { UseShellExecute = true, Verb = "runas", WorkingDirectory = folder });
                return process is null ? ElevationOutcome.Failed : ElevationOutcome.Approved;
            }
            catch (Win32Exception exception) { return exception.NativeErrorCode == 1223 ? ElevationOutcome.Declined : ElevationOutcome.Failed; }
        }, ct);
        return process;
    }
}
