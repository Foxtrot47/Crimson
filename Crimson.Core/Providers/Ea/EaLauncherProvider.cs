using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Providers.Ea;

public sealed class EaLauncherProvider(EaAuthentication auth, EaLibrary library, EaInstallManager installer, EaCatalog catalog,
    EaStoreGames storeGames) : ILauncherProvider
{
    public const string ProviderId = "ea";
    public string Id => ProviderId;
    public string DisplayName => "EA app";
    public ILauncherAuthentication Authentication => auth;
    public ILauncherLibrary Library => library;
    public ILauncherInstaller Installer => installer;
    public ILauncherStore Store { get; } = new EaStore(catalog, storeGames);
    public static string NativeId(string appName)
    {
        var id = GameId.Parse(appName);
        if (id.ProviderId != ProviderId) throw new ArgumentException("Expected a qualified EA offer ID.", nameof(appName));
        return id.LocalId;
    }
}

public sealed class EaStore(EaCatalog catalog, EaStoreGames games) : ILauncherStore
{
    public static Uri Home { get; } = new("https://www.ea.com/games/library/pc-download");
    public string DisplayName => "EA";
    public Uri HomeUri => Home;
    /// <summary>EA's website has no search page, so this opens its game list.</summary>
    public Uri CreateSearchUri(string query) => Home;
    public Uri CreateProductUri(string productId) => ProductUri(productId);
    internal static Uri ProductUri(string slug) =>
        new("https://www.ea.com/games/" + string.Join("/", slug.Split('/').Select(Uri.EscapeDataString)));
    public Task<IReadOnlyList<StoreProduct>> SearchStore(string query, CancellationToken cancellationToken = default) =>
        games.SearchAsync(query, cancellationToken);
    public void ClearCache()
    {
        catalog.ClearMetadata();
        games.Clear();
    }
}
