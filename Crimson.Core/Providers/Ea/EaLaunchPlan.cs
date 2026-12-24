using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Crimson.Resources;

namespace Crimson.Providers.Ea;

public sealed class EaLaunchException(string message) : Exception(message);
public sealed record EaLaunchPlan(string Executable, string Arguments, string InstallPath, string ContentId, string Locale);

public static class EaLaunch
{
    public const string BfnContentId = "194814";
    public const string MohpaContentId = "1019521";
    public static bool Supports(string contentId) => contentId is BfnContentId or MohpaContentId;

    /// <summary>Titles of the games <see cref="Supports"/> accepts; game titles stay out of the translated catalog.</summary>
    private static readonly string[] s_supportedTitles = ["Plants vs. Zombies: Battle for Neighborville", "Medal of Honor: Pacific Assault"];
    public static string CompatibilityNotice => UiStrings.Format(UiStrings.EaCompatibilityNoticeFormat, string.Join(", ", s_supportedTitles));

    public static EaLaunchPlan Resolve(EaOffer offer, EaInstalledGame installed)
    {
        if (!Supports(offer.ContentId)) throw new EaLaunchException(CompatibilityNotice);
        if (installed.NeedsRepair || installed.SetupPending) throw new EaLaunchException(UiStrings.RepairRequired);
        var root = EaPaths.Root(installed.InstallPath);
        var manifest = ReadManifest(EaPaths.Resolve(root, installed.ManifestPath));
        if (!manifest.ContentIds.Contains(offer.ContentId, StringComparer.Ordinal))
            throw new InvalidDataException("The installation belongs to a different EA game.");
        foreach (var launcher in manifest.Launchers.OrderBy(item => item.Trial).ThenBy(IsSetupTool).ThenBy(item => item.Uid, StringComparer.Ordinal))
        {
            var executable = EaPaths.Resolve(root, RelativeExecutable(launcher.FilePath));
            if (File.Exists(executable))
                return new EaLaunchPlan(executable, LaunchArguments(launcher, executable, offer.ContentId), root, offer.ContentId, installed.Locale);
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
        if (contentId == BfnContentId &&
            !Path.GetFileName(executable).Equals("EAAntiCheat.GameServiceLauncher.exe", StringComparison.OrdinalIgnoreCase))
            throw new EaLaunchException(UiStrings.RepairRequired);
        return contentId == MohpaContentId && launcher.Uid == "2-2" ? launcher.Arguments + " nolauncher" : launcher.Arguments;
    }

    public static string RunToPlayCode(DateOnly date)
    {
        var value = unchecked((uint)((104729 * date.Year) ^ (350377 * date.Day) ^ (224737 * date.Month)));
        return (value ^ (value << 16) ^ (value >> 16)).ToString(CultureInfo.InvariantCulture);
    }
}
