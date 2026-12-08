using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Crimson.Providers.Ubisoft;

/// <summary>Public game facts the Ubisoft Connect GraphQL gateway publishes for one space.</summary>
public sealed record UbisoftCatalogGame(string? Name, string? Description, DateTimeOffset? ReleaseDate, string? WebsiteUrl);

/// <summary>
/// Game page data from the Ubisoft Connect GraphQL gateway, keyed by space ID. The gateway has no developer,
/// publisher, genre or screenshot fields; publisher comes from the product configuration instead.
/// </summary>
public sealed class UbisoftGameCatalog(UbisoftApi api, Func<string>? locale = null)
{
    private const string GameQuery =
        "query Game($spaceId: String!) { game(spaceId: $spaceId) { name description releaseDate websiteUrl } }";
    private const string PlaytimeQuery =
        "query Playtime($spaceId: String!) { game(spaceId: $spaceId) { viewer { meta { playTime } } } }";

    private readonly Func<string> _locale = locale ?? (() => CultureInfo.CurrentUICulture.Name);
    private readonly ConcurrentDictionary<(string SpaceId, string Locale), Task<UbisoftCatalogGame?>> _games = new();

    /// <summary>Public, account-independent data: one request per space and locale, shared by concurrent callers.
    /// A failed request is forgotten so the next call retries.</summary>
    public async Task<UbisoftCatalogGame?> GetGameAsync(UbisoftSession session, string spaceId, CancellationToken token = default)
    {
        var key = (spaceId, _locale());
        var request = _games.GetOrAdd(key, entry => FetchGameAsync(session, entry.SpaceId, entry.Locale));
        try
        {
            return await request.WaitAsync(token);
        }
        catch when (!token.IsCancellationRequested)
        {
            _games.TryRemove(new(key, request));
            throw;
        }
    }

    /// <summary>
    /// The last successfully fetched game for this space and locale, without starting or waiting on a
    /// request. A store-page link needs this synchronously; it is only non-null once <see cref="GetGameAsync"/>
    /// has already completed for the same space and locale, which the game page requests as soon as it loads.
    /// </summary>
    public UbisoftCatalogGame? TryGetCached(string spaceId, string? locale = null) =>
        _games.TryGetValue((spaceId, locale ?? _locale()), out var request) && request.IsCompletedSuccessfully
            ? request.Result
            : null;

    /// <summary>Drops every cached game so the next lookup reaches the gateway again.</summary>
    public void ClearCache() => _games.Clear();

    /// <summary>Seconds played as Ubisoft records them; null when Ubisoft has no record for the account.</summary>
    public async Task<long?> GetPlaytimeSecondsAsync(UbisoftSession session, string spaceId, CancellationToken token = default)
    {
        var game = Game(await api.Graph(session, PlaytimeQuery, new JsonObject { ["spaceId"] = spaceId }, null, token));
        return game is { } node &&
            Child(node, "viewer") is { } viewer &&
            Child(viewer, "meta") is { } meta &&
            meta.TryGetProperty("playTime", out var playTime) &&
            playTime.ValueKind == JsonValueKind.Number &&
            playTime.TryGetInt64(out var seconds) && seconds >= 0
                ? seconds
                : null;
    }

    private async Task<UbisoftCatalogGame?> FetchGameAsync(UbisoftSession session, string spaceId, string locale)
    {
        // Shared by every waiter, so no single caller's cancellation applies; the HTTP client timeout bounds it.
        var response = await api.Graph(session, GameQuery, new JsonObject { ["spaceId"] = spaceId },
            string.IsNullOrWhiteSpace(locale) ? null : locale, CancellationToken.None);
        if (Game(response) is not { } game) return null;
        return new UbisoftCatalogGame(
            Text(game, "name"),
            Text(game, "description"),
            DateTimeOffset.TryParse(Text(game, "releaseDate"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var released) ? released : null,
            Uri.TryCreate(Text(game, "websiteUrl"), UriKind.Absolute, out var website) && website.Scheme == Uri.UriSchemeHttps
                ? website.AbsoluteUri
                : null);
    }

    private static JsonElement? Game(JsonElement response) =>
        Child(response, "data") is { } data ? Child(data, "game") : null;

    private static JsonElement? Child(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var child) &&
        child.ValueKind == JsonValueKind.Object ? child : null;

    private static string? Text(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;
}
