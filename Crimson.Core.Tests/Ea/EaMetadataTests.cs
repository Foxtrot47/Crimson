using System.Globalization;
using System.Net;
using System.Text.Json;
using Crimson.Providers;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaMetadataTests
{
    private const string Cover = "https://app-images.ea.com/games/test/cover.jpg";
    private const string Landscape = "https://app-images.ea.com/games/test/wide.jpg";
    private const string Screenshot = "https://app-images.ea.com/games/test/screenshot.jpg";

    [Theory]
    [InlineData(EaTitles.MohpaContentId, null)]
    [InlineData("unlisted", "It might not start")]
    [InlineData(EaTitles.BfHardlineContentId, "It might not start")]
    public async Task A_game_that_may_not_start_says_so_outside_its_description(string contentId, string? notice)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var cached = await context.Catalog.GetAsync();
        await EaCatalogTests.WriteCache(context, cached with { Offers = [cached.Offers[0] with { ContentId = contentId, Metadata = null }] });
        var library = Library(context, new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector));
        await library.GetLibraryData();
        var details = library.GetGameDetails(EaTestContext.App)!;
        Assert.Null(details.Description);
        if (notice is null) Assert.Null(details.LaunchNotice);
        else Assert.Contains(notice, details.LaunchNotice);
    }

    [Theory]
    [InlineData(EaTitles.Bf3ContentId, true)]
    [InlineData(EaTitles.Bf4ContentId, false)]
    [InlineData("unsupported", false)]
    public async Task Only_games_whose_servers_fail_joins_warn_about_multiplayer(string contentId, bool warns)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var cached = await context.Catalog.GetAsync();
        await EaCatalogTests.WriteCache(context, cached with { Offers = [cached.Offers[0] with { ContentId = contentId }] });
        var library = Library(context, new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector));
        await library.GetLibraryData();
        Assert.Equal(warns, library.GetGameDetails(EaTestContext.App)!.ServiceNotice is not null);
    }

    [Fact]
    public async Task Public_metadata_populates_library_and_details_and_survives_restart_offline()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.MetadataResponse = Respond;
        var library = Library(context);
        var game = Assert.Single(await library.GetLibraryData());
        Assert.Equal("Localized Test Game", game.AppTitle);
        Assert.Equal(Cover, game.CoverImageUrl);
        Assert.Equal(Landscape, game.LandscapeImageUrl);
        Assert.Equal("Test Studio", library.GetGameDetails(EaTestContext.App)!.DeveloperName);
        Assert.Equal("Explore & discover.", library.GetGameDetails(EaTestContext.App)!.Description);
        var details = await library.GetStoreProductDetails(EaTestContext.App);
        Assert.NotNull(details);
        Assert.Equal("Test Publisher", details.PublisherName);
        Assert.Equal(new DateTimeOffset(2020, 5, 6, 0, 0, 0, TimeSpan.Zero), details.ReleaseDate);
        Assert.Equal("Adventure", Assert.Single(details.Tags).Name);
        var requirements = Assert.Single(details.WindowsRequirements);
        Assert.Equal("OS: Windows 10\nMemory: 8 GB", requirements.Minimum);
        Assert.Equal("Memory: 16 GB", requirements.Recommended);
        Assert.Equal(Screenshot, Assert.Single(details.Images, image => image.Type == "featuredMedia").Url);
        await library.GetStoreProductDetails(EaTestContext.App);
        Assert.Equal(1, context.MetadataRequests);
        Assert.Equal(1, context.MediaRequests);

        context.ApiResponse = (_, _) => throw new HttpRequestException("offline");
        var reopened = new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector);
        var restarted = Library(context, reopened);
        Assert.Equal(Cover, Assert.Single(await restarted.GetLibraryData()).CoverImageUrl);
        Assert.Equal(Screenshot, Assert.Single((await restarted.GetStoreProductDetails(EaTestContext.App))!.Images,
            image => image.Type == "featuredMedia").Url);

        await context.Connect(EaTestContext.Session("other-user"));
        Assert.Null(reopened.Snapshot);
        Assert.Null(restarted.GetGameInfo(EaTestContext.App));
        Assert.Null(await restarted.GetStoreProductDetails(EaTestContext.App));
    }

    [Fact]
    public async Task Older_catalogs_acquire_artwork_without_waiting_for_entitlement_expiry()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var file = Path.Combine(context.ProviderRoot, "library",
            ProviderDataPaths.GameFileKey(new GameId("ea", EaTestContext.Session().Identity.UserId)) + ".dat");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var legacy = new { UserId = EaTestContext.Session().Identity.UserId, RefreshedAt = DateTimeOffset.UtcNow, Offers = new[] { EaTestContext.Offer } };
        await File.WriteAllTextAsync(file, context.Protector.Protect(JsonSerializer.Serialize(legacy)));
        context.MetadataResponse = Respond;
        // The cached library is shown at once; its artwork arrives through the background refresh.
        Assert.Null(Assert.Single((await context.Catalog.GetAsync()).Offers).Metadata);
        await context.Catalog.BackgroundRefresh.WaitAsync(TimeSpan.FromSeconds(5));
        var snapshot = context.Catalog.Snapshot!;
        Assert.Equal(Cover, Assert.Single(snapshot.Offers).Metadata!.CoverImageUrl);
        Assert.Equal(1, context.MetadataRequests);
        Assert.Equal(legacy.RefreshedAt, snapshot.RefreshedAt);
    }

    [Fact]
    public async Task Optional_metadata_failures_do_not_hide_entitlements_or_erase_cached_artwork()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.MetadataResponse = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var first = await context.Catalog.GetAsync();
        Assert.Equal(EaTestContext.Offer.OfferId, Assert.Single(first.Offers).OfferId);
        Assert.Null(first.Offers[0].Metadata);
        Assert.Same(first, await context.Catalog.GetAsync());
        Assert.Equal(1, context.MetadataRequests);

        context.MetadataResponse = Respond;
        Assert.Equal(Cover, Assert.Single((await context.Catalog.GetAsync(force: true)).Offers).Metadata!.CoverImageUrl);
        context.MetadataResponse = (_, _) => Task.FromResult(EaTestContext.Json(new { errors = new[] { new { message = "schema changed" } } }));
        context.CatalogVersion = "2.0";
        var refreshed = Assert.Single((await context.Catalog.GetAsync(force: true)).Offers);
        Assert.Equal("2.0", refreshed.Version);
        Assert.Equal(Cover, refreshed.Metadata!.CoverImageUrl);
        var details = await Library(context).GetStoreProductDetails(EaTestContext.App);
        Assert.Equal("Explore & discover.", details!.LongDescription);
        Assert.DoesNotContain(details.Images, image => image.Type == "featuredMedia");
    }

    [Fact]
    public async Task Details_and_screenshots_EA_failed_to_send_are_asked_for_again_soon()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.Catalog.MetadataRetryInterval = TimeSpan.Zero;
        context.MetadataResponse = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        Assert.Null(Assert.Single((await context.Catalog.GetAsync()).Offers).Metadata);
        await context.Catalog.GetDetailsAsync(EaTestContext.App);

        context.MetadataResponse = Respond;
        await context.Catalog.GetAsync();
        await context.Catalog.BackgroundRefresh.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Cover, Assert.Single(context.Catalog.Snapshot!.Offers).Metadata!.CoverImageUrl);
        Assert.NotEmpty((await context.Catalog.GetDetailsAsync(EaTestContext.App))!.Metadata!.Screenshots);
    }

    [Fact]
    public async Task A_failed_batch_does_not_discard_other_products_and_foreign_ids_are_ignored()
    {
        var offers = Enumerable.Range(0, 17).Select(index => EaTestContext.Offer with { OfferId = "offer-" + index }).ToArray();
        using var http = new HttpClient(new EaTestContext.Handler(async (request, ct) =>
        {
            Assert.Null(request.Headers.Authorization);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var ids = json.RootElement.GetProperty("variables").GetProperty("offerIds").EnumerateArray().ToArray();
            if (ids[0].GetString() == "offer-0") throw new HttpRequestException("one unavailable batch");
            return EaTestContext.Json(new
            {
                data = new
                {
                    gameProducts = new
                    {
                        items = new[]
                        {
                            new { originOfferId = "offer-16", baseItem = new { title = "Correct game" } },
                            new { originOfferId = "foreign", baseItem = new { title = "Wrong game" } }
                        }
                    }
                }
            });
        }));
        var (metadata, isComplete) = await new EaMetadata(new EaApi(http)).GetOffersAsync(offers, "en-US", CancellationToken.None);
        Assert.False(isComplete);
        Assert.Equal("offer-16", Assert.Single(metadata).Key);
        Assert.Equal("Correct game", metadata["offer-16"].Title);
    }

    [Theory]
    [InlineData("http://app-images.ea.com/unsafe.jpg")]
    [InlineData("https://ea.com.example.test/unsafe.jpg")]
    [InlineData("https://user:password@app-images.ea.com/unsafe.jpg")]
    [InlineData("https://app-images.ea.com:444/unsafe.jpg")]
    [InlineData("file:///C:/unsafe.jpg")]
    public async Task Untrusted_images_are_skipped_before_using_a_safe_fallback(string untrusted)
    {
        using var http = new HttpClient(new EaTestContext.Handler((_, _) => Task.FromResult(EaTestContext.Json(new
        {
            data = new
            {
                gameProducts = new
                {
                    items = new[]
                    {
                        new
                        {
                            originOfferId = EaTestContext.Offer.OfferId,
                            baseItem = new
                            {
                                packArt = new { aspect9x16Image = new { path = untrusted }, largestImage = new { path = Cover } },
                                keyArt = new { aspect16x9Image = new { path = untrusted } }
                            }
                        }
                    }
                }
            }
        }))));
        var metadata = Assert.Single((await new EaMetadata(new EaApi(http)).GetOffersAsync(
            [EaTestContext.Offer], "en-US", CancellationToken.None)).Offers).Value;
        Assert.Equal(Cover, metadata.CoverImageUrl);
        Assert.Null(metadata.LandscapeImageUrl);
    }

    [Fact]
    public async Task Locale_changes_refresh_metadata_without_reusing_the_previous_screenshot_cache()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            await using var context = new EaTestContext();
            await context.Connect();
            context.MetadataResponse = Respond;
            await context.Catalog.GetAsync();
            await context.Catalog.GetDetailsAsync(EaTestContext.App);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("en-US", Assert.Single((await context.Catalog.GetAsync()).Offers).Metadata!.Locale);
            await context.Catalog.BackgroundRefresh.WaitAsync(TimeSpan.FromSeconds(5));
            var refreshed = context.Catalog.Snapshot!;
            Assert.Equal("de-DE", Assert.Single(refreshed.Offers).Metadata!.Locale);
            Assert.Empty(refreshed.Offers[0].Metadata!.Screenshots);
            await context.Catalog.GetDetailsAsync(EaTestContext.App);
            Assert.Equal(2, context.MetadataRequests);
            Assert.Equal(2, context.MediaRequests);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [Fact]
    public async Task Cancellation_and_account_changes_during_metadata_fetch_cannot_publish_a_stale_library()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        using var cancellation = new CancellationTokenSource();
        context.MetadataResponse = (_, ct) =>
        {
            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Details());
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.Catalog.GetAsync(ct: cancellation.Token));
        Assert.Null(context.Catalog.Snapshot);

        context.MetadataResponse = async (_, _) =>
        {
            await context.Connect(EaTestContext.Session("another-user"));
            return Details();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.Catalog.GetAsync());
        Assert.Null(context.Catalog.Snapshot);
    }

    [Fact]
    public async Task Account_changes_while_loading_screenshots_do_not_return_the_previous_owners_details()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.MetadataResponse = Respond;
        await context.Catalog.GetAsync();
        context.MetadataResponse = async (_, _) =>
        {
            await context.Connect(EaTestContext.Session("another-user"));
            return Media();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Library(context).GetStoreProductDetails(EaTestContext.App));
        Assert.Null(context.Catalog.Snapshot);
    }

    private static EaLibrary Library(EaTestContext context, EaCatalog? catalog = null) =>
        new(context.Auth, catalog ?? context.Catalog, context.Installed, new UnusedRuntime(), Serilog.Core.Logger.None);

    private static async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Null(request.Headers.Authorization);
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
        Assert.Equal(CultureInfo.CurrentUICulture.Name is "" ? "en-US" : CultureInfo.CurrentUICulture.Name,
            body.RootElement.GetProperty("variables").GetProperty("locale").GetString());
        if (request.RequestUri!.AbsoluteUri == EaMetadata.ContentfulEndpoint)
        {
            Assert.Equal("test-game", body.RootElement.GetProperty("variables").GetProperty("slug").GetString());
            return Media();
        }
        return Details();
    }

    private static HttpResponseMessage Details() => EaTestContext.Json(new
    {
        data = new
        {
            gameProducts = new
            {
                items = new[]
                {
                    new
                    {
                        originOfferId = EaTestContext.Offer.OfferId,
                        baseItem = new
                        {
                            title = "Localized Test Game",
                            description = "",
                            shortDescription = "<p>Explore &amp; discover.</p>",
                            releaseDate = "2020-05-06",
                            studio = new { name = "Test Studio" },
                            publisher = new { name = "Test Publisher" },
                            genres = new[] { new { name = "Adventure" }, new { name = "Adventure" }, new { name = "" } },
                            packArt = new { aspect9x16Image = new { path = Cover } },
                            keyArt = new { aspect16x9Image = new { path = Landscape } },
                            systemRequirements = new[]
                            {
                                new { platform = "PC", minimum = "<b>OS:</b> Windows 10<br>Memory: 8 GB", recommended = "<b>Memory:</b> 16 GB" },
                                new { platform = "MAC", minimum = "Not a Windows requirement", recommended = "" }
                            }
                        }
                    }
                }
            }
        }
    });

    private static HttpResponseMessage Media() => EaTestContext.Json(new
    {
        data = new
        {
            gameHubCollection = new
            {
                items = new[]
                {
                    new
                    {
                        unownedLayoutCollection = new
                        {
                            items = new[]
                            {
                                new
                                {
                                    screenshotsAndVideosCollection = new
                                    {
                                        items = new object[]
                                        {
                                            new { image = new { url = Screenshot } },
                                            new { image = new { url = Screenshot } },
                                            new { image = new { url = "https://untrusted.test/image.jpg" } },
                                            new { version = new { url = "https://youtube.com/watch?v=not-an-image" } }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    });

    private sealed class UnusedRuntime : IEaRuntime
    {
        public Task<IEaRunningGame> StartAsync(EaSession session, EaOffer offer, EaInstalledGame installed, string? battlelogArguments, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
