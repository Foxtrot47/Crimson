using Crimson.Models;

namespace Crimson.Providers;

/// <summary>Shell-facing data. Provider protocol objects never cross this boundary.</summary>
public sealed class LauncherGame
{
    public required GameId Id { get; init; }
    public string AppName => Id.ToString();
    public required string AppTitle { get; init; }
    public string? CoverImageUrl { get; init; }
    public string? LandscapeImageUrl { get; init; }

    /// <summary>Transparent title logo drawn over cover art that has no title of its own.</summary>
    public string? LogoImageUrl { get; init; }
    public bool IsDownloadableContent { get; init; }

    /// <summary>An add-on whose files are part of its game's own download: owning it unlocks it, and there is nothing to install or remove.</summary>
    public bool IsIncludedInGame { get; init; }
    public bool CanLaunch { get; init; } = true;

    /// <summary>False when the store no longer offers this product for download.</summary>
    public bool CanInstall { get; init; } = true;

    /// <summary>The store lists the product but has not opened it for download yet.</summary>
    public bool IsComingSoon { get; init; }

    /// <summary>
    /// The folder name the store itself uses. Titles can hold characters some games cannot start from: Battle for Neighborville quits
    /// when its path contains a trademark sign.
    /// </summary>
    public string? StoreFolderName { get; init; }
    public LauncherInstallation? LocalAppState { get; init; }
    public bool IsDlc() => IsDownloadableContent;
}

public sealed record LauncherInstallation(InstallState InstallStatus, string InstallPath);
