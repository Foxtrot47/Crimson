using System.Globalization;
using System.Net;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaStoreGamesTests
{
    private static readonly object s_price = new { displayTotal = "$9.99" };

    [Theory]
    [InlineData("battlefield", "battlefield-6,battlefield-1,battlefield-5")] // The list's own order: newest first
    [InlineData("battlefield 1", "battlefield-1")]
    [InlineData("Battlefield 5", "battlefield-5")] // Titled "Battlefield V"
    [InlineData("mirrors edge", "mirrors-edge-catalyst")]
    [InlineData("Mirror’s Edge™", "mirrors-edge-catalyst")]
    [InlineData("edge mirror", "mirrors-edge-catalyst")]
    [InlineData("pokemon", "pokémon")]
    [InlineData("crysis", "crysis,crysis-2")] // An exact title comes before a newer sequel
    [InlineData("edge", "edge-of-reality,mirrors-edge-catalyst")] // Titles starting with it come before newer ones containing it
    [InlineData("ＣＲＹＳＩＳ ２", "crysis-2")]
    [InlineData("mirror´s edge", "mirrors-edge-catalyst")]
    [InlineData("スターウォーズ", "star")]
    [InlineData("поле", "")] // Not the start of a word
    [InlineData("crysis 2 \ud83d", "crysis-2")] // An emoji cut in half
    [InlineData("トルフィールド", "translated")]
    [InlineData("ield", "")] // Not the start of a word
    [InlineData("mobile", "")]
    [InlineData("™", "")]
    public async Task Titles_are_matched_the_way_people_type_them(string query, string expected)
    {
        await using var context = Store(
            Game("battlefield-6", "Battlefield™ 6"), Game("battlefield-1", "Battlefield™ 1\n"), Game("battlefield-5", "Battlefield™ V"),
            Game("mirrors-edge-catalyst", "Mirror's Edge™ Catalyst"), Game("pokémon", "Pokémon"),
            Game("crysis-2", "Crysis® 2"), Game("crysis", "Crysis®"), Game("translated", "バトルフィールド"),
            Game("star", "スター・ウォーズ"), Game("cyrillic", "Чистополе"), Game("edge-of-reality", "Edge of Reality"),
            Game("the-sims-mobile", "The Sims™ Mobile", price: null));
        var products = await new EaStoreGames(context.Api).SearchAsync(query, default);
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), products.Select(product => product.ProductId.Split('/')[1]));
    }

    [Fact]
    public async Task Every_page_is_loaded_once_and_results_open_the_product_page()
    {
        await using var context = Store(Enumerable.Range(1, 45).Select(number => Game($"game-{number}", $"Game {number}")).ToArray());
        var requests = context.ApiResponse!;
        var count = 0;
        context.ApiResponse = (request, ct) =>
        {
            Interlocked.Increment(ref count);
            Assert.Null(request.Headers.Authorization);
            return requests(request, ct);
        };
        var store = new EaStore(context.Catalog, new EaStoreGames(context.Api));
        var product = Assert.Single(await store.SearchStore("game 45"));
        Assert.Equal(("ea", "Game 45"), (product.ProviderId, product.Title));
        Assert.Equal("https://www.ea.com/games/series/game-45", store.CreateProductUri(product.ProductId).AbsoluteUri);
        Assert.Equal("https://drop-assets.ea.com/game-45.jpg?im=Crop&imwidth=200", product.ImageUrl);
        Assert.Equal(5, (await store.SearchStore("game")).Count);
        Assert.Equal(3, count);
        store.ClearCache();
        await store.SearchStore("game");
        Assert.Equal(6, count);
    }

    [Fact]
    public async Task A_newer_query_does_not_restart_the_load()
    {
        await using var context = Store(Game("fe", "Fe"));
        var respond = context.ApiResponse!;
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var count = 0;
        context.ApiResponse = async (request, ct) =>
        {
            Interlocked.Increment(ref count);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return await respond(request, ct);
        };
        var games = new EaStoreGames(context.Api);
        using var cancellation = new CancellationTokenSource();
        var first = games.SearchAsync("f", cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var second = games.SearchAsync("fe", default);
        release.SetResult();
        Assert.Single(await second);
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData(60, 1)]
    [InlineData(0, 2)]
    public async Task A_failed_load_is_tried_again_after_a_pause(int retrySeconds, int expectedRequests)
    {
        await using var context = Store(Game("fe", "Fe"));
        var respond = context.ApiResponse!;
        var count = 0;
        context.ApiResponse = (request, ct) => ++count == 1
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)) : respond(request, ct);
        var games = new EaStoreGames(context.Api) { RetryInterval = TimeSpan.FromSeconds(retrySeconds) };
        Assert.Empty(await games.SearchAsync("fe", default));
        Assert.Equal(expectedRequests - 1, (await games.SearchAsync("fe", default)).Count);
        Assert.Equal(expectedRequests, count);
    }

    [Theory]
    [InlineData("""{"items":[],"totalItems":"208"}""")]
    [InlineData("""{"items":[],"totalItems":null}""")]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{"totalItems":1}""")]
    [InlineData("[]")]
    [InlineData("<html>")]
    [InlineData("""{"items":[{"slug":"fe","franchiseSlug":"fe","title":"\ud800","price":{}}],"totalItems":1}""")]
    public async Task An_unexpected_reply_does_not_stop_later_searches(string reply)
    {
        await using var context = Store(Game("fe", "Fe"));
        var respond = context.ApiResponse!;
        var count = 0;
        context.ApiResponse = (request, ct) => ++count == 1
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) }) : respond(request, ct);
        var games = new EaStoreGames(context.Api) { RetryInterval = TimeSpan.Zero };
        Assert.Empty(await games.SearchAsync("fe", default));
        Assert.Single(await games.SearchAsync("fe", default));
    }

    [Fact]
    public async Task A_list_with_a_missing_page_is_not_kept()
    {
        await using var context = Store(Enumerable.Range(1, 45).Select(number => Game($"game-{number}", $"Game {number}")).ToArray());
        var respond = context.ApiResponse!;
        var fails = true;
        context.ApiResponse = (request, ct) => fails && request.RequestUri!.Query.Contains("offset=40")
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)) : respond(request, ct);
        var games = new EaStoreGames(context.Api) { RetryInterval = TimeSpan.Zero };
        Assert.Empty(await games.SearchAsync("game 1", default));
        fails = false;
        Assert.Single(await games.SearchAsync("game 45", default));
    }

    [Theory]
    [InlineData("en-US", "en")]
    [InlineData("de-AT", "de")]
    [InlineData("pt-BR", "pt-br")]
    [InlineData("zh-CN", "zh-hans")]
    [InlineData("zh-TW", "zh-hant")]
    [InlineData("ml-IN", "en")]
    [InlineData("", "en")]
    public void The_list_is_requested_in_a_language_EA_accepts(string culture, string expected) =>
        Assert.Equal(expected, EaStoreGames.Locale(CultureInfo.GetCultureInfo(culture)));

    private static object Game(string slug, string title) => Game(slug, title, s_price);
    private static object Game(string slug, string title, object? price) =>
        new { slug, title, franchiseSlug = "series", price, packArt = new { ar3X4 = $"https://drop-assets.ea.com/{slug}.jpg?im=Crop" } };

    private static EaTestContext Store(params object[] games) => new()
    {
        ApiResponse = (request, _) =>
        {
            Assert.StartsWith(EaStoreGames.Endpoint, request.RequestUri!.AbsoluteUri);
            var offset = int.Parse(request.RequestUri.Query.Split("offset=")[1].Split('&')[0]);
            return Task.FromResult(EaTestContext.Json(new { items = games.Skip(offset).Take(EaStoreGames.PageSize), totalItems = games.Length }));
        }
    };
}
