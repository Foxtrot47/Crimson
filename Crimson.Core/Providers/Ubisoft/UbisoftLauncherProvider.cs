using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Providers.Ubisoft;

public sealed class UbisoftLauncherProvider(UbisoftAuthentication auth, UbisoftLibrary library,
    UbisoftInstallManager? installer = null, UbisoftGameCatalog? catalog = null)
    : ILauncherProvider
{
    public const string ProviderId = "ubisoft";
    public string Id => ProviderId;
    public string DisplayName => "Ubisoft Connect";
    public ILauncherAuthentication Authentication => auth;
    public ILauncherLibrary Library => library;
    public ILauncherInstaller? Installer => installer;
    public ILauncherStore? Store { get; } = catalog is null ? null : new StoreAdapter(catalog);

    /// <summary>
    /// Ubisoft publishes no public store search API, so results come only from the embedded page itself;
    /// product links reuse <see cref="UbisoftLibrary.GetStorePageUri"/>'s already-fetched catalog data.
    /// </summary>
    private sealed class StoreAdapter(UbisoftGameCatalog catalog) : ILauncherStore
    {
        public string DisplayName => "Ubisoft Store";
        public Uri HomeUri { get; } = new("https://store.ubisoft.com/");
        public Uri CreateSearchUri(string query) =>
            new(HomeUri, $"us/search/?q={Uri.EscapeDataString(query.Trim())}&lang=en_US");
        public Uri CreateProductUri(string productId) =>
            Uri.TryCreate(productId, UriKind.Absolute, out var uri) && UbisoftStorePolicy.IsAllowedStoreUri(uri)
                ? uri
                : HomeUri;
        public Task<IReadOnlyList<StoreProduct>> SearchStore(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<StoreProduct>>([]);
        public void ClearCache() => catalog.ClearCache();
    }
}
