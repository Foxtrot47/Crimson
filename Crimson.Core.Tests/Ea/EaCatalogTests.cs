using System.Net;
using System.Text;
using System.Text.Json;
using Crimson.Providers;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaCatalogTests
{
    [Fact]
    public async Task Pagination_filters_inactive_entitlements_and_does_not_propagate_linked_store_suppression()
    {
        var pages = 0;
        using var http = new HttpClient(new EaTestContext.Handler(async (request, ct) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var query = json.RootElement.GetProperty("query").GetString()!;
            if (query.Contains("getLegacyEntitlements"))
            {
                pages++;
                Assert.Equal(pages == 1 ? JsonValueKind.Null : JsonValueKind.String,
                    json.RootElement.GetProperty("variables").GetProperty("next").ValueKind);
                return EaTestContext.Json(new
                {
                    data = new
                    {
                        me = new
                        {
                            legacyEntitlements = new
                            {
                                next = pages == 1 ? "page-2" : null,
                                items = pages == 1
                                    ? new[] { Entitlement("old"), Entitlement("addon"), Entitlement("steam", external: "STEAM") }
                                    : new[] { Entitlement("keep"), Entitlement("disabled", status: "DISABLED"), Entitlement("expired", expired: true) }
                            }
                        }
                    }
                });
            }
            var requested = json.RootElement.GetProperty("variables").GetProperty("offerIds").EnumerateArray().Select(id => id.GetString()).ToArray();
            Assert.DoesNotContain("disabled", requested);
            Assert.DoesNotContain("expired", requested);
            return EaTestContext.Json(new
            {
                data = new
                {
                    legacyOffers = new[]
                    {
                        Offer("old"), Offer("addon", "ExtraContent", ["old"]),
                        Offer("steam", suppressed: ["keep"]), Offer("keep")
                    },
                    gameProducts = new { items = new[] { new { originOfferId = "keep", name = "Localized Game", gameSlug = "test-game" } } }
                }
            });
        }));
        var catalog = await new EaApi(http).GetCatalogAsync(EaTestContext.Session(), CancellationToken.None);
        Assert.Equal(2, pages);
        Assert.Equal(["addon", "keep", "old", "steam"], catalog.Offers.Select(offer => offer.OfferId).Order().ToArray());
        Assert.Equal("old", Assert.Single(catalog.Offers, offer => offer.IsReplaced).OfferId);
        Assert.Equal("Localized Game", catalog.Offers.Single(offer => offer.OfferId == "keep").Title);
    }

    [Fact]
    public async Task Repeated_entitlement_cursors_are_rejected_instead_of_looping()
    {
        using var http = new HttpClient(new EaTestContext.Handler((_, _) => Task.FromResult(EaTestContext.Json(new
        {
            data = new { me = new { legacyEntitlements = new { next = "same", items = Array.Empty<object>() } } }
        }))));
        await Assert.ThrowsAsync<InvalidDataException>(() => new EaApi(http).GetCatalogAsync(EaTestContext.Session(), CancellationToken.None));
    }

    [Fact]
    public async Task Offline_cache_is_retained_for_its_owner_but_never_another_account()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var cached = await context.Catalog.GetAsync();
        context.Catalog.Invalidate();
        var requests = 0;
        context.ApiResponse = (_, _) =>
        {
            requests++;
            throw new HttpRequestException("synthetic offline failure");
        };
        Assert.Same(cached, await context.Catalog.GetAsync());
        // Starting an installed game offline must not wait for retries.
        Assert.Equal(1, requests);
        await context.Connect(EaTestContext.Session("another-user"));
        Assert.Null(context.Catalog.Snapshot);
        requests = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => context.Catalog.GetAsync());
        Assert.Equal(Crimson.Utils.ConnectionRetry.Retries + 1, requests);
    }

    [Fact]
    public async Task A_rejected_account_is_not_treated_as_a_network_cache_fallback()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await context.Catalog.GetAsync();
        context.Catalog.Invalidate();
        context.ApiResponse = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await Assert.ThrowsAsync<EaApiException>(() => context.Catalog.GetAsync());
    }

    [Fact]
    public async Task A_stale_cache_is_returned_at_once_and_refreshed_once_in_the_background()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var cached = await context.Catalog.GetAsync();
        await WriteCache(context, cached with { RefreshedAt = DateTimeOffset.UtcNow.AddHours(-1) });
        context.CatalogVersion = "2.0";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entitlementRequests = 0;
        using var http = new HttpClient(new EaTestContext.Handler(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            if (body.Contains("getLegacyEntitlements", StringComparison.Ordinal)) Interlocked.Increment(ref entitlementRequests);
            await release.Task.WaitAsync(ct);
            return await Forward(context.Http, request, body, ct);
        }));
        // A cold start: the library comes from disk while EA does not answer.
        var catalog = new EaCatalog(context.Auth, new EaApi(http), context.ProviderRoot, context.Protector);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.Changed += () => { if (catalog.Snapshot?.Offers.Single().Version == "2.0") refreshed.TrySetResult(); };

        Assert.Equal("1.0", Assert.Single((await catalog.GetAsync().WaitAsync(TimeSpan.FromSeconds(5))).Offers).Version);
        Assert.Equal("1.0", Assert.Single((await catalog.GetAsync().WaitAsync(TimeSpan.FromSeconds(5))).Offers).Version);
        release.SetResult();
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await catalog.BackgroundRefresh.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, entitlementRequests);
        Assert.Equal("2.0", Assert.Single((await catalog.GetAsync()).Offers).Version);
    }

    [Fact]
    public async Task An_empty_entitlement_reply_is_held_until_a_second_one_confirms_it()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var cached = await context.Catalog.GetAsync();
        context.ApiResponse = (_, _) => Task.FromResult(EaTestContext.Json(new
        {
            data = new { me = new { legacyEntitlements = new { items = Array.Empty<object>() } } }
        }));

        context.Catalog.Invalidate();
        Assert.Same(cached, await context.Catalog.GetAsync());
        var restarted = new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector);
        Assert.Single((await restarted.GetAsync()).Offers);

        context.Catalog.Invalidate();
        Assert.Empty((await context.Catalog.GetAsync()).Offers);
    }

    [Theory]
    [InlineData("{\"errors\":[{\"message\":\"synthetic outage\"}]}")]
    [InlineData("{ not json")]
    public async Task Degraded_service_replies_keep_the_cached_library(string body)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var cached = await context.Catalog.GetAsync();
        context.Catalog.Invalidate();
        context.ApiResponse = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
        Assert.Same(cached, await context.Catalog.GetAsync());
    }

    [Fact]
    public async Task An_invalidation_during_a_refresh_is_not_lost()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        EaCatalog? catalog = null;
        var requests = 0;
        using var http = new HttpClient(new EaTestContext.Handler(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            // The user leaves the store, maybe after buying a game, while an older request is still on its way.
            if (body.Contains("getLegacyEntitlements", StringComparison.Ordinal) && ++requests == 1) catalog!.Invalidate();
            return await Forward(context.Http, request, body, ct);
        }));
        catalog = new EaCatalog(context.Auth, new EaApi(http), context.ProviderRoot, context.Protector);
        await catalog.GetAsync();
        await catalog.GetAsync();
        Assert.Equal(2, requests);
        await catalog.GetAsync();
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task Empty_catalog_fields_fall_back_like_missing_ones()
    {
        using var http = new HttpClient(new EaTestContext.Handler(async (request, ct) =>
            (await request.Content!.ReadAsStringAsync(ct)).Contains("getLegacyEntitlements")
                ? EaTestContext.Json(new { data = new { me = new { legacyEntitlements = new { items = new[] { Entitlement("game") } } } } })
                : EaTestContext.Json(new
                {
                    data = new
                    {
                        legacyOffers = new[]
                        {
                            new
                            {
                                offerId = "game", displayName = "Game", dipManifestRelativePath = "", softwarePlatform = "", basePlatform = "PCWIN",
                                downloads = new[] { new { gameVersion = "", version = "1.0" } }
                            }
                        },
                        gameProducts = new { items = new[] { new { originOfferId = "game", name = "", baseItem = new { title = "" } } } }
                    }
                })));
        var offer = Assert.Single((await new EaApi(http).GetCatalogAsync(EaTestContext.Session(), CancellationToken.None)).Offers);
        Assert.Equal(("Game", "PCWIN", "1.0", "__Installer/installerdata.xml"), (offer.Title, offer.Platform, offer.Version, offer.ManifestPath));
    }

    [Fact]
    public async Task A_cache_write_failure_does_not_discard_the_fetched_library()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        // A directory in place of the cache file makes every write fail.
        Directory.CreateDirectory(CacheFile(context, "test-user"));
        var snapshot = await context.Catalog.GetAsync();
        Assert.Single(snapshot.Offers);
        Assert.Same(snapshot, context.Catalog.Snapshot);
        Assert.NotNull(await context.Catalog.GetDetailsAsync(EaTestContext.App));
    }

    [Fact]
    public async Task Slow_screenshots_do_not_hold_up_the_library()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await context.Catalog.GetAsync();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.MetadataResponse = async (request, ct) =>
        {
            if (!(await request.Content!.ReadAsStringAsync(ct)).Contains("CrimsonGameMedia"))
                return EaTestContext.Json(new { data = new { gameProducts = new { items = Array.Empty<object>() } } });
            requested.TrySetResult();
            await release.Task.WaitAsync(ct);
            return EaTestContext.Json(new { data = new { gameHubCollection = new { items = Array.Empty<object>() } } });
        };
        var details = context.Catalog.GetDetailsAsync(EaTestContext.App);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await context.Catalog.GetAsync(force: true).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(details.IsCompleted);
        release.SetResult();
        Assert.NotNull((await details)!.Metadata!.ScreenshotsCheckedAt);
    }

    [Fact]
    public async Task Change_observers_run_after_the_catalog_is_released()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var reentered = false;
        // A synchronous observer that reads the catalog again must not wait on the catalog's own lock.
        context.Catalog.Changed += () =>
            reentered = Task.Run(() => context.Catalog.GetDetailsAsync(EaTestContext.App)).Wait(TimeSpan.FromSeconds(5));
        await context.Catalog.GetAsync();
        Assert.True(reentered);
    }

    internal static string CacheFile(EaTestContext context, string userId) => Path.Combine(context.ProviderRoot, "library",
        ProviderDataPaths.GameFileKey(new GameId(EaLauncherProvider.ProviderId, userId)) + ".dat");
    internal static async Task WriteCache(EaTestContext context, EaCatalogSnapshot snapshot) =>
        await File.WriteAllTextAsync(CacheFile(context, snapshot.UserId),
            context.Protector.Protect(JsonSerializer.Serialize(snapshot, EaJsonContext.Default.EaCatalogSnapshot)));
    private static async Task<HttpResponseMessage> Forward(HttpClient target, HttpRequestMessage request, string body, CancellationToken ct)
    {
        using var copy = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        foreach (var header in request.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return await target.SendAsync(copy, ct);
    }

    private static object Entitlement(string id, string status = "ACTIVE", string external = "", bool expired = false) =>
        new { productId = id, status, externalType = external, isSubscriptionExpired = expired, entitlementType = "ORIGIN_DOWNLOAD" };
    private static object Offer(string id, string type = "FullGame", string[]? suppressed = null) =>
        new { offerId = id, displayType = type, suppressedOfferIds = suppressed ?? [] };
}
