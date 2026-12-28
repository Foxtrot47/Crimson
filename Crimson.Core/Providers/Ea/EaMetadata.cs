using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Serilog;

namespace Crimson.Providers.Ea;

public sealed record EaGameMetadata
{
    public string Locale { get; init; } = "";
    public string? Title { get; init; }
    public string? CoverImageUrl { get; init; }
    public string? LandscapeImageUrl { get; init; }
    /// <summary>Transparent title logo EA draws over art that carries no title of its own.</summary>
    public string? LogoImageUrl { get; init; }
    public string? Description { get; init; }
    public string? ShortDescription { get; init; }
    public string? DeveloperName { get; init; }
    public string? PublisherName { get; init; }
    public DateTimeOffset? ReleaseDate { get; init; }
    public IReadOnlyList<StoreProductTag> Tags { get; init; } = [];
    public IReadOnlyList<StoreSystemRequirement> WindowsRequirements { get; init; } = [];
    public IReadOnlyList<StoreProductImage> Screenshots { get; init; } = [];
    public DateTimeOffset? ScreenshotsCheckedAt { get; init; }
}

internal sealed class EaMetadata
{
    private readonly EaApi _api;
    private readonly ILogger _log;

    public EaMetadata(EaApi api, ILogger? logger = null)
    {
        _api = api;
        _log = logger ?? Serilog.Core.Logger.None;
    }

    internal const string ContentfulEndpoint = "https://contentful-proxy.juno.ea.com/graphql";
    internal const string DetailsQuery = """
        query CrimsonGameMetadata($offerIds: [String!]!, $locale: Locale) {
          gameProducts(offerIds: $offerIds, locale: $locale) {
            items {
              originOfferId
              baseItem {
                title description shortDescription releaseDate
                genres { name }
                publisher { name }
                studio { name }
                systemRequirements { minimum recommended platform }
                packArt { aspect9x16Image { path } largestImage { path } aspect2x1Image { path } }
                keyArt { aspect16x9Image { path } aspect1x1Image { path } largestImage { path } }
                primaryLogo { largestImage { path } }
              }
            }
          }
        }
        """;
    internal const string MediaQuery = """
        query CrimsonGameMedia($slug: String!, $locale: String!) {
          gameHubCollection(where: {videoGame: {internalName: $slug}}, locale: $locale, limit: 1) {
            items {
              unownedLayoutCollection(limit: 50) {
                items {
                  ... on SectionVideosScreenshots {
                    screenshotsAndVideosCollection(limit: 16) {
                      items { ... on Screenshot { image { url } } }
                    }
                  }
                }
              }
            }
          }
        }
        """;

    internal static string CurrentLocale =>
        string.IsNullOrEmpty(CultureInfo.CurrentUICulture.Name) ? "en-US" : CultureInfo.CurrentUICulture.Name;

    /// <returns>The details EA sent, and whether every request for them succeeded.</returns>
    public async Task<(IReadOnlyDictionary<string, EaGameMetadata> Offers, bool IsComplete)> GetOffersAsync(
        IReadOnlyList<EaOffer> offers, string locale, CancellationToken ct)
    {
        var isComplete = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var gate = new SemaphoreSlim(3);
        var batches = await Task.WhenAll(offers.Where(offer => offer.IsBaseGame || offer.CanInstall).Select(offer => offer.OfferId)
            .Distinct(StringComparer.Ordinal).Chunk(16).Select(async ids =>
            {
                try
                {
                    await gate.WaitAsync(timeout.Token);
                    try
                    {
                        // Public product facts never need the account's access token.
                        var data = await _api.GraphQlAsync(null, DetailsQuery, writer =>
                        {
                            writer.WriteString("locale", locale);
                            writer.WriteStartArray("offerIds");
                            foreach (var id in ids) writer.WriteStringValue(id);
                            writer.WriteEndArray();
                        }, timeout.Token);
                        return EaApi.Array(EaApi.Object(data, "gameProducts"), "items")
                            .Where(item => ids.Contains(EaApi.Text(item, "originOfferId"), StringComparer.Ordinal) &&
                                EaApi.Object(item, "baseItem").ValueKind == JsonValueKind.Object)
                            .Select(item => new KeyValuePair<string, EaGameMetadata>(
                                EaApi.Text(item, "originOfferId")!, Parse(EaApi.Object(item, "baseItem"), locale)))
                            .ToArray();
                    }
                    finally { gate.Release(); }
                }
                catch (Exception error) when (OptionalFailure(error, ct))
                {
                    _log.Warning("EA public game metadata is unavailable ({ErrorType})", error.GetType().Name);
                    isComplete = false;
                    return [];
                }
            }));
        ct.ThrowIfCancellationRequested();
        return (batches.SelectMany(batch => batch).GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.Ordinal), isComplete);
    }

    public async Task<IReadOnlyList<StoreProductImage>?> GetScreenshotsAsync(string slug, string locale, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var data = await _api.GraphQlAsync(null, MediaQuery, writer =>
            {
                writer.WriteString("slug", slug);
                writer.WriteString("locale", locale);
            }, timeout.Token, ContentfulEndpoint);
            return EaApi.Array(EaApi.Object(data, "gameHubCollection"), "items")
                .SelectMany(hub => EaApi.Array(EaApi.Object(hub, "unownedLayoutCollection"), "items"))
                .SelectMany(section => EaApi.Array(EaApi.Object(section, "screenshotsAndVideosCollection"), "items"))
                .Select(item => Artwork(EaApi.Text(EaApi.Object(item, "image"), "url")))
                .OfType<string>().Distinct(StringComparer.Ordinal).Take(8)
                .Select(url => new StoreProductImage { Type = "featuredMedia", Url = url }).ToArray();
        }
        catch (Exception error) when (OptionalFailure(error, ct))
        {
            _log.Warning("EA public game screenshots are unavailable ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    private static EaGameMetadata Parse(JsonElement game, string locale)
    {
        var pack = EaApi.Object(game, "packArt");
        var key = EaApi.Object(game, "keyArt");
        return new EaGameMetadata
        {
            Locale = locale,
            Title = NonEmpty(EaApi.Text(game, "title")),
            // The EA app shows title-bearing art: portrait pack art, else the square key art, before any untyped rendition.
            CoverImageUrl = Image(pack, "aspect9x16Image") ?? Image(key, "aspect1x1Image") ?? Image(pack, "largestImage"),
            LandscapeImageUrl = Image(key, "aspect16x9Image") ?? Image(key, "largestImage") ?? Image(pack, "aspect2x1Image"),
            LogoImageUrl = Image(EaApi.Object(game, "primaryLogo"), "largestImage"),
            Description = NonEmpty(StoreDescriptionFormatter.ToPlainText(EaApi.Text(game, "description"))),
            ShortDescription = NonEmpty(StoreDescriptionFormatter.ToPlainText(EaApi.Text(game, "shortDescription"))),
            DeveloperName = NonEmpty(EaApi.Text(EaApi.Object(game, "studio"), "name")),
            PublisherName = NonEmpty(EaApi.Text(EaApi.Object(game, "publisher"), "name")),
            ReleaseDate = DateTimeOffset.TryParse(EaApi.Text(game, "releaseDate"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var released) ? released : null,
            Tags = EaApi.Array(game, "genres").Select(genre => NonEmpty(EaApi.Text(genre, "name")))
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(name => new StoreProductTag { Name = name }).ToArray(),
            WindowsRequirements = EaApi.Array(game, "systemRequirements")
                .Where(requirement => EaApi.Text(requirement, "platform") is "PC" or "PCWIN" or "Windows")
                .Select(requirement => new StoreSystemRequirement
                {
                    Title = "PC",
                    Minimum = NonEmpty(StoreDescriptionFormatter.ToPlainText(EaApi.Text(requirement, "minimum"))),
                    Recommended = NonEmpty(StoreDescriptionFormatter.ToPlainText(EaApi.Text(requirement, "recommended")))
                })
                .Where(requirement => requirement.Minimum is not null || requirement.Recommended is not null).ToArray()
        };
    }

    private static string? Image(JsonElement rendition, string aspect) =>
        Artwork(EaApi.Text(EaApi.Object(rendition, aspect), "path"));
    private static string? Artwork(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try { return new EaContentPolicy().RequireArtworkUri(url).AbsoluteUri; }
        catch (InvalidOperationException) { return null; }
    }
    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    private static bool OptionalFailure(Exception error, CancellationToken ct) => !ct.IsCancellationRequested &&
        error is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException;
}
