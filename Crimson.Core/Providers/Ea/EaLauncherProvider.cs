using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Providers.Ea;

public sealed class EaLauncherProvider(EaAuthentication auth, EaLibrary library, EaInstallManager installer, EaCatalog catalog)
    : ILauncherProvider
{
    public const string ProviderId = "ea";
    public string Id => ProviderId;
    public string DisplayName => "EA app";
    public ILauncherAuthentication Authentication => auth;
    public ILauncherLibrary Library => library;
    public ILauncherInstaller Installer => installer;
    public ILauncherStore Store { get; } = new EaStore(catalog);
    public static string NativeId(string appName)
    {
        var id = GameId.Parse(appName);
        if (id.ProviderId != ProviderId) throw new ArgumentException("Expected a qualified EA offer ID.", nameof(appName));
        return id.LocalId;
    }
}

public sealed class EaStore(EaCatalog catalog) : ILauncherStore
{
    public static Uri Home { get; } = new("https://www.ea.com/games/library/pc-download");
    public string DisplayName => "EA";
    public Uri HomeUri => Home;
    public Uri CreateSearchUri(string query) => new("https://www.ea.com/search?searchString=" + Uri.EscapeDataString(query.Trim()));
    public Uri CreateProductUri(string productId) => ProductUri(productId);
    internal static Uri ProductUri(string slug) =>
        new("https://www.ea.com/games/" + string.Join("/", slug.Split('/').Select(Uri.EscapeDataString)));
    public Task<IReadOnlyList<StoreProduct>> SearchStore(string query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<StoreProduct>>([]);
    }
    public void ClearCache() => catalog.ClearMetadata();
}
