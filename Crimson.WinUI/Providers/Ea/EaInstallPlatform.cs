using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Crimson.Resources;
using Microsoft.Win32;
using Serilog;

namespace Crimson.Providers.Ea;

public sealed class EaInstallPlatform(ElevationNotice elevation, ILogger log) : IEaInstallPlatform
{
    private const string OrganizationOid = "2.5.4.10";
    private const string FolderVariable = "{installLocation}";

    public Task<IReadOnlyList<string>> FindInstallFoldersAsync(CancellationToken ct) => Task.Run<IReadOnlyList<string>>(() =>
        Registrations(ct).Select(game => game.Folder).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), ct);

    /// <summary>EA games in Windows' list of installed apps.</summary>
    private static List<(string Folder, string? UninstallCommand)> Registrations(CancellationToken ct)
    {
        var games = new List<(string, string?)>();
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
                        game.GetValue("InstallLocation") is string folder && Path.IsPathFullyQualified(folder))
                        games.Add((Path.GetFullPath(folder), game.GetValue("UninstallString") as string));
                }
                catch (Exception error) when (IsUnreadable(error)) { }
            }
        }
        return games;
    }

    private static bool IsUnreadable(Exception error) => error is UnauthorizedAccessException or SecurityException or IOException;

    public async Task RunTouchupAsync(EaManifest manifest, EaInstalledGame installed, ActionType action, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(manifest.Touchup.FilePath)) return;
        var file = EaPaths.Resolve(installed.InstallPath, manifest.Touchup.FilePath.TrimStart('/', '\\'));
        if (!File.Exists(file) || !Path.GetFileName(file).Equals("Touchup.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The EA touchup executable is missing or unsupported.");
        using var fileLock = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (installed.BaseOfferId is null) await RequireEaSignatureAsync(file, ct);
        else if (!await HasEaSignatureAsync(file, ct))
        {
            // EA signed some with a certificate Windows does not trust, or not at all. An add-on's setup only registers its uninstaller,
            // so the add-on works without it.
            log.Warning("EA add-on setup skipped: its signature did not verify");
            return;
        }
        var arguments = TouchupArguments(manifest, installed, action);
        ct.ThrowIfCancellationRequested();
        using var process = await StartTouchupAsync(file, arguments, installed.InstallPath, ct)
            ?? throw new EaOperationException(new OperationFailure(OperationFailureKind.Permission, "ea_setup_pending",
                UiStrings.EaElevationRequired, UiStrings.RetryTheRepairIfItFailsAgainReportTheProblem, true));
        // Do not cancel a signed installer halfway through its registry/prerequisite updates.
        await process.WaitForExitAsync();
        log.Information("EA setup exited with code {ExitCode}; details are in InstallLog.txt beside it", process.ExitCode);
        // 3010 and 1641: setup succeeded and Windows needs a restart.
        if (process.ExitCode is not (0 or 3010 or 1641))
            throw new EaOperationException(new OperationFailure(OperationFailureKind.Unknown, "ea_setup_failed",
                UiStrings.EaSetupFailed, UiStrings.RetryTheOperationIfItFailsAgainReportTheProblem, true));
    }

    public async Task<bool> RunCleanupAsync(EaInstalledGame installed, CancellationToken ct)
    {
        if (FindCleanup(installed, ct) is not { } file) return true;
        using var fileLock = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        await RequireEaSignatureAsync(file, ct);
        ct.ThrowIfCancellationRequested();
        // The program removes its own folder afterwards, so it must not be the working directory.
        var cleanup = new ProcessStartInfo(file, CleanupOperation(installed) + " -autologging")
        { UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory };
        var reason = installed.BaseOfferId is null ? UiStrings.EaCleanupRequired : UiStrings.EaAddonCleanupRequired;
        using var process = await StartElevatedAsync(cleanup, reason, ct)
            ?? throw new EaOperationException(new OperationFailure(OperationFailureKind.Permission, "ea_cleanup_declined",
                reason, UiStrings.RetryTheOperationIfItFailsAgainReportTheProblem, true));
        await process.WaitForExitAsync();
        log.Information("EA cleanup exited with code {ExitCode}", process.ExitCode);
        // Older versions also exit with 0 when the user answers No; the registration goes last, so only its absence means done.
        return FindCleanup(installed, CancellationToken.None) is null;
    }

    private static string CleanupOperation(EaInstalledGame installed) => installed.BaseOfferId is null ? "uninstall_game" : "uninstall_pdlc";

    private static string? FindCleanup(EaInstalledGame installed, CancellationToken ct)
    {
        var commands = installed.BaseOfferId is null
            ? Registrations(ct).Where(game => IsSameFolder(game.Folder, installed.InstallPath)).Select(game => game.UninstallCommand)
            : AddonUninstallCommands(installed);
        return commands.Select(command => CleanupProgram(command, CleanupOperation(installed))).FirstOrDefault(File.Exists);
    }

    /// <summary>EA's setup lists an add-on under its game's own key, by the name of its folder in <c>__Installer/DLC</c>.</summary>
    private static List<string> AddonUninstallCommands(EaInstalledGame addon)
    {
        var commands = new List<string>();
        var name = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(addon.ManifestPath)));
        if (string.IsNullOrEmpty(name)) return commands;
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var games = root.OpenSubKey(@"SOFTWARE\EA Games");
            foreach (var title in games?.GetSubKeyNames() ?? [])
            {
                try
                {
                    using var game = games!.OpenSubKey(title);
                    if (game?.GetValue("Install Dir") is not string folder || !Path.IsPathFullyQualified(folder) ||
                        !IsSameFolder(folder, addon.InstallPath)) continue;
                    using var registration = game.OpenSubKey($@"DLCs\{name}");
                    if (registration?.GetValue("UninstallerPath") is string program)
                        commands.Add($"\"{program.Trim('"')}\" {registration.GetValue("UninstallerArgs")}");
                }
                catch (Exception error) when (IsUnreadable(error)) { }
            }
        }
        return commands;
    }

    private static bool IsSameFolder(string first, string second) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(first))
            .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The program of an uninstall command, when it is EA's cleanup in the shared folder only administrators can write to. The script
    /// beside it is not signed, so a copy anywhere else is not trusted.
    /// </summary>
    internal static string? CleanupProgram(string? command, string operation)
    {
        if (command?.Split('"', 3) is not ["", var program, var arguments] || !Path.IsPathFullyQualified(program) ||
            !arguments.TrimStart().StartsWith(operation, StringComparison.Ordinal)) return null;
        program = Path.GetFullPath(program);
        return Path.GetFileName(program).Equals("Cleanup.exe", StringComparison.OrdinalIgnoreCase) &&
            new[] { Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86 }
                .Any(folder => program.StartsWith(Path.Combine(Environment.GetFolderPath(folder), "EAInstaller") + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
            ? program : null;
    }

    public async Task UnlockFolderAsync(string folder, CancellationToken ct)
    {
        var unlock = UnlockCommand(folder);
        unlock.UseShellExecute = true;
        using var process = await StartElevatedAsync(unlock, UiStrings.EaUnlockRequired, ct)
            ?? throw new EaOperationException(new OperationFailure(OperationFailureKind.Permission, "ea_setup_folder_locked",
                UiStrings.EaUnlockRequired, UiStrings.RetryTheOperationIfItFailsAgainReportTheProblem, true));
        await process.WaitForExitAsync();
        log.Information("EA setup folder unlock exited with code {ExitCode}", process.ExitCode);
        if (process.ExitCode != 0) throw new UnauthorizedAccessException("The EA setup folder could not be unlocked.");
    }

    /// <summary>Replaces the permissions of the folder and everything in it with the ones inherited from its parent.</summary>
    internal static ProcessStartInfo UnlockCommand(string folder)
    {
        // icacls follows links even with /L, so as administrator it would also reset permissions outside the game.
        var everything = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        if (new DirectoryInfo(folder).EnumerateFileSystemInfos("*", everything).Any(entry => entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException("The EA setup folder contains a link; refusing to change its permissions.");
        return new(Path.Combine(Environment.SystemDirectory, "icacls.exe"), $"\"{folder}\" /reset /T /Q")
        { WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true };
    }

    private async Task RequireEaSignatureAsync(string file, CancellationToken ct)
    {
        if (!await HasEaSignatureAsync(file, ct)) throw new InvalidDataException("The EA touchup signature did not verify.");
    }

    private async Task<bool> HasEaSignatureAsync(string file, CancellationToken ct)
    {
        try { return await IsSignedByEaAsync(file, ct); }
        catch (IOException)
        {
            log.Warning("EA setup did not start: Windows PowerShell could not check its signature");
            throw;
        }
    }

    internal static async Task<bool> IsSignedByEaAsync(string file, CancellationToken ct)
    {
        var signer = await EaWindows.PowerShellAsync("""
            $ErrorActionPreference = 'Stop'
            $signature = Get-AuthenticodeSignature -LiteralPath $env:CRIMSON_EA_FILE
            if ($signature.Status -eq 'Valid') { [Convert]::ToBase64String($signature.SignerCertificate.RawData) }
            """, ct, file);
        if (signer.Length == 0) return false;
        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(signer));
        return IsEa(certificate.SubjectName);
    }

    /// <summary>
    /// Compares the whole organization, the part a certificate authority vouches for. Setup can run as administrator, so neither a
    /// longer company name nor a common name that merely contains EA's may pass.
    /// </summary>
    internal static bool IsEa(X500DistinguishedName subject) => subject.EnumerateRelativeDistinguishedNames()
        .Where(name => !name.HasMultipleElements && name.GetSingleElementType().Value == OrganizationOid)
        .Select(name => name.GetSingleElementValue()).ToArray() is ["Electronic Arts" or "Electronic Arts, Inc." or "Electronic Arts Inc."];

    internal static string TouchupArguments(EaManifest manifest, EaInstalledGame installed, ActionType action)
    {
        var template = action switch
        {
            ActionType.Update => manifest.Touchup.UpdateArguments,
            ActionType.Repair => manifest.Touchup.RepairArguments,
            _ => manifest.Touchup.InstallArguments
        };
        if (string.IsNullOrEmpty(template)) template = manifest.Touchup.InstallArguments;
        var arguments = string.Join(' ', [template, .. manifest.SetupOptions])
            .Replace("{locale}", manifest.ResolveLocale(installed.Locale), StringComparison.Ordinal);
        // Checked before the folder goes in, because its name may hold braces of its own.
        if (arguments.Replace(FolderVariable, "", StringComparison.Ordinal).AsSpan().ContainsAny('{', '}'))
            throw new InvalidDataException("Unsupported EA touchup arguments.");
        return arguments.Replace(FolderVariable, installed.InstallPath, StringComparison.Ordinal);
    }

    /// <summary>Null when the installer needs elevation and the user declined it or it could not start.</summary>
    private async Task<Process?> StartTouchupAsync(string file, string arguments, string folder, CancellationToken ct)
    {
        var setup = new ProcessStartInfo(file, arguments) { UseShellExecute = false, WorkingDirectory = folder };
        try { return Process.Start(setup); }
        catch (Win32Exception error) when (error.NativeErrorCode == 740)
        {
            setup.UseShellExecute = true;
            return await StartElevatedAsync(setup, UiStrings.EaElevationRequired, ct);
        }
    }

    private async Task<Process?> StartElevatedAsync(ProcessStartInfo command, string reason, CancellationToken ct)
    {
        command.Verb = "runas";
        Process? process = null;
        await elevation.RunAsync(new[] { reason }, () =>
        {
            try
            {
                process = Process.Start(command);
                return process is null ? ElevationOutcome.Failed : ElevationOutcome.Approved;
            }
            catch (Win32Exception exception) { return exception.NativeErrorCode == 1223 ? ElevationOutcome.Declined : ElevationOutcome.Failed; }
        }, ct);
        return process;
    }
}
