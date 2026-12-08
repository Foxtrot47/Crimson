using System.Net.Http;
using Crimson.Providers;
using Crimson.Providers.Ubisoft;

namespace Crimson.Tests.Ubisoft;

public sealed class UbisoftLauncherProviderTests
{
    [Theory]
    [InlineData("https://store.ubisoft.com/us/trackmania/123.html", true)]
    [InlineData("https://store.ubi.com/us/trackmania/123.html", true)]
    [InlineData("http://store.ubisoft.com/us/trackmania/123.html", false)]
    [InlineData("https://game.ubisoft.com/", false)]
    [InlineData("https://evil.test/store.ubisoft.com", false)]
    [InlineData("https://store.ubisoft.com:8443/us/game.html", false)]
    [InlineData("https://user@store.ubisoft.com/us/game.html", false)]
    public void IsAllowedStoreUriAcceptsOnlyUbisoftsOwnStorefront(string uri, bool expected) =>
        Assert.Equal(expected, UbisoftStorePolicy.IsAllowedStoreUri(new Uri(uri)));

    [Fact]
    public void StoreIsAbsentWithoutACatalog()
    {
        var provider = new UbisoftLauncherProvider(null!, null!);

        Assert.Null(provider.Store);
    }

    [Fact]
    public async Task StoreSearchesAndLinksThroughUbisoftsOwnStorefrontOnly()
    {
        var catalog = new UbisoftGameCatalog(new UbisoftApi(new HttpClient()));
        var provider = new UbisoftLauncherProvider(null!, null!, catalog: catalog);
        var store = provider.Store!;

        Assert.Equal(new Uri("https://store.ubisoft.com/"), store.HomeUri);
        Assert.Equal("https://store.ubisoft.com/us/search/?q=trackmania&lang=en_US",
            store.CreateSearchUri("trackmania").AbsoluteUri);
        Assert.Equal("https://store.ubisoft.com/us/trackmania/123.html",
            store.CreateProductUri("https://store.ubisoft.com/us/trackmania/123.html").AbsoluteUri);
        // Ubisoft has no public store search API; an unrecognized product ID falls back to the storefront home.
        Assert.Equal(store.HomeUri, store.CreateProductUri("not-a-uri"));
        Assert.Empty(await store.SearchStore("trackmania"));
    }
}
