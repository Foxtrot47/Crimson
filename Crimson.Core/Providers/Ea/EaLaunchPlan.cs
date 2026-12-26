using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Crimson.Resources;

namespace Crimson.Providers.Ea;

public sealed class EaLaunchException(string message) : Exception(message);
/// <param name="ContentIds">Every content ID the installed package answers to; the SDK client may present any of them.</param>
public sealed record EaLaunchPlan(string Executable, string Arguments, string InstallPath, EaTitle Title, IReadOnlyList<string> ContentIds)
{
    // Arguments can carry Battlelog join credentials.
    public override string ToString() => "EA launch plan";
}

public static class EaLaunch
{
    /// <param name="battlelogArguments">Battlelog's join parameters, or null to open the game itself.</param>
    public static EaLaunchPlan Resolve(EaOffer offer, EaInstalledGame installed, string? battlelogArguments = null)
    {
        var title = EaTitles.Find(offer.ContentId) ?? throw new EaLaunchException(UiStrings.EaLaunchFailed);
        if (battlelogArguments is not null && title.Battlelog is null) throw new EaLaunchException(UiStrings.EaLaunchFailed);
        if (installed.NeedsRepair || installed.SetupPending) throw new EaLaunchException(UiStrings.RepairRequired);
        var root = EaPaths.Root(installed.InstallPath);
        var manifest = ReadManifest(EaPaths.Resolve(root, installed.ManifestPath));
        if (!manifest.BelongsTo(offer))
            throw new InvalidDataException("The installation belongs to a different EA game.");
        var (executable, arguments) = battlelogArguments is not null ? FromBattlelog(manifest, root, title.Battlelog!, battlelogArguments)
            : title.MenuExecutable is { } menu ? (EaPaths.Resolve(root, menu), title.MenuArguments)
            : FromManifest(manifest, root, title);
        if (!File.Exists(executable)) throw new EaLaunchException(UiStrings.RepairRequired);
        return new EaLaunchPlan(executable, arguments, root, title, manifest.ContentIds);
    }

    private static (string Executable, string Arguments) FromBattlelog(EaManifest manifest, string root, EaBattlelogTitle battlelog, string arguments)
    {
        foreach (var launcher in manifest.Launchers.OrderBy(item => item.Trial))
        {
            var executable = EaPaths.Resolve(root, RelativeExecutable(launcher.FilePath));
            if (Path.GetFileName(executable).Equals(battlelog.Launcher, StringComparison.OrdinalIgnoreCase))
                return (executable, launcher.Arguments + " " + arguments);
        }
        // Battlefield 3's package lists no launchers at all.
        return (EaPaths.Resolve(root, battlelog.Launcher), arguments);
    }

    private static (string Executable, string Arguments) FromManifest(EaManifest manifest, string root, EaTitle title)
    {
        foreach (var launcher in manifest.Launchers.OrderBy(item => item.Trial).ThenBy(IsSetupTool).ThenBy(item => item.Uid, StringComparer.Ordinal))
        {
            var executable = EaPaths.Resolve(root, RelativeExecutable(launcher.FilePath));
            if (File.Exists(executable)) return (executable, LaunchArguments(launcher, executable, title.ContentId));
        }
        throw new EaLaunchException(UiStrings.RepairRequired);
    }

    private static EaManifest ReadManifest(string file)
    {
        if (!File.Exists(file) || new FileInfo(file).Length > EaManifest.MaximumBytes)
            throw new EaLaunchException(UiStrings.RepairRequired);
        return EaManifest.Parse(File.ReadAllText(file));
    }

    private static bool IsSetupTool(EaManifestLauncher launcher)
    {
        var text = launcher.Name + launcher.FilePath;
        return text.Contains("config", StringComparison.OrdinalIgnoreCase) || text.Contains("setup", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Drops the leading <c>[registry key]</c> that stands for the installation folder.</summary>
    private static string RelativeExecutable(string path)
    {
        if (!path.StartsWith('[')) return path;
        var closing = path.LastIndexOf(']');
        if (closing < 0) throw new InvalidDataException("Invalid EA launcher registry path.");
        return path[(closing + 1)..].TrimStart('/', '\\');
    }

    private static string LaunchArguments(EaManifestLauncher launcher, string executable, string contentId)
    {
        if (launcher.Elevated) throw new EaLaunchException(UiStrings.EaElevationRequired);
        if (contentId == EaTitles.BfnContentId &&
            !Path.GetFileName(executable).Equals("EAAntiCheat.GameServiceLauncher.exe", StringComparison.OrdinalIgnoreCase))
            throw new EaLaunchException(UiStrings.RepairRequired);
        return contentId == EaTitles.MohpaContentId && launcher.Uid == "2-2" ? launcher.Arguments + " nolauncher" : launcher.Arguments;
    }

    public static string RunToPlayCode(DateOnly date)
    {
        var value = unchecked((uint)((104729 * date.Year) ^ (350377 * date.Day) ^ (224737 * date.Month)));
        return (value ^ (value << 16) ^ (value >> 16)).ToString(CultureInfo.InvariantCulture);
    }
}
