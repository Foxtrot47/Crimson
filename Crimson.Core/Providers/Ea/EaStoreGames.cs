using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace Crimson.Providers.Ea;

/// <summary>
/// The games on EA's website. Its public list has no text search, so it is loaded once and searched here.
/// Requests carry no account data.
/// </summary>
public sealed class EaStoreGames(EaApi api, ILogger? logger = null)
{
    internal const string Endpoint = "https://drop-api.ea.com/game/list";
    internal const int PageSize = 20;
    private const int MaxResults = 5;
    private static readonly TimeSpan s_lifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);
    private static readonly HashSet<string> s_locales =
    [
        "en", "ar", "cs", "da", "de", "es", "es-mx", "fi", "fr", "id", "it", "ja", "ko", "nb", "nl", "pl", "pt-br",
        "ro", "ru", "sv", "th", "tr", "zh-hans", "zh-hant"
    ];

    private readonly Lock _sync = new();
    private Task<GameList>? _games;
    private string _locale = "";

    /// <summary>How long a failed load is left alone, so typing does not repeat it with every key.</summary>
    internal TimeSpan RetryInterval { get; init; } = TimeSpan.FromMinutes(1);

    public async Task<IReadOnlyList<StoreProduct>> SearchAsync(string query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = Normalize(query);
        if (text.Length == 0) return [];
        var words = text.Split(' ');
        // A newer query cancels this one, but not the load they share.
        var list = await GetAsync(Locale(CultureInfo.CurrentUICulture)).WaitAsync(ct);
        return list.Games.Select(game => (game.Product, Rank: game.Rank(text, words))).Where(match => match.Rank is not null)
            .OrderBy(match => match.Rank).Take(MaxResults).Select(match => match.Product).ToArray();
    }

    public void Clear()
    {
        lock (_sync) _games = null;
    }

    private Task<GameList> GetAsync(string locale)
    {
        lock (_sync)
        {
            if (_games is not null && _locale == locale && (!_games.IsCompleted || _games.IsCompletedSuccessfully && IsCurrent(_games.Result)))
                return _games;
            _locale = locale;
            return _games = Task.Run(async () => new GameList(await LoadAsync(locale), DateTimeOffset.UtcNow));
        }
    }

    private bool IsCurrent(GameList list) =>
        DateTimeOffset.UtcNow - list.LoadedAt < (list.Games.Count > 0 ? s_lifetime : RetryInterval);

    private async Task<IReadOnlyList<Game>> LoadAsync(string locale)
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        using var gate = new SemaphoreSlim(6);
        try
        {
            var first = await PageAsync(0);
            if (!first.TryGetProperty("totalItems", out var count) || count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var total))
                throw new InvalidDataException("EA returned no game count.");
            var pages = (Math.Min(total, 1000) + PageSize - 1) / PageSize;
            var rest = await Task.WhenAll(Enumerable.Range(1, Math.Max(0, pages - 1)).Select(page => PageAsync(page * PageSize)));
            return rest.Prepend(first).SelectMany(page => EaApi.Array(page, "items")).Select(Game.Parse).OfType<Game>()
                .DistinctBy(game => game.Product.ProductId).ToArray();
        }
        // InvalidOperationException: a text that is not valid Unicode.
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException
            or OperationCanceledException or InvalidOperationException)
        {
            logger?.Warning("EA store games are unavailable ({ErrorType})", error.GetType().Name);
            return [];
        }

        async Task<JsonElement> PageAsync(int offset)
        {
            await gate.WaitAsync(timeout.Token);
            try
            {
                var page = await api.GetPublicJsonAsync(
                    $"{Endpoint}?limit={PageSize}&offset={offset}&orderBy=releaseDate:desc&locale={locale}", timeout.Token);
                return page.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                    ? page : throw new InvalidDataException("EA returned no games.");
            }
            finally { gate.Release(); }
        }
    }

    /// <summary>The closest language EA's website has.</summary>
    internal static string Locale(CultureInfo culture)
    {
        for (; culture.Name.Length > 0; culture = culture.Parent)
            if (s_locales.TryGetValue(culture.Name.ToLowerInvariant(), out var locale)) return locale;
        return "en";
    }

    /// <summary>Lower-case words without accents, trademark signs or apostrophes: "Mirror's Edge™" becomes "mirrors edge".</summary>
    private static string Normalize(string text)
    {
        // Compatibility forms make full-width and ordinary letters equal, but would spell ™ out as "TM".
        // Half a surrogate pair, left when a long query is cut, cannot be normalized at all.
        var plain = string.Concat(text.Where(character => !IgnoredCharacters.Contains(character) && !char.IsSurrogate(character) &&
            char.GetUnicodeCategory(character) != UnicodeCategory.OtherNotAssigned));
        var result = new StringBuilder(plain.Length);
        foreach (var character in plain.Normalize(NormalizationForm.FormKD))
        {
            if (char.IsLetterOrDigit(character)) result.Append(char.ToLowerInvariant(character));
            else if (char.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark &&
                result.Length > 0 && result[^1] != ' ') result.Append(' ');
        }
        return result.ToString().TrimEnd();
    }

    private const string IgnoredCharacters = "™®℠©'’‘´`ʼ＇・";

    /// <summary>Thai, Japanese and Chinese are written without spaces, so they have no word starts to look for.</summary>
    private static bool HasWordStarts(char character) => character is not (>= '\u0E00' and <= '\u0E7F' or >= '\u3040' and <= '\u9FFF');

    private sealed record GameList(IReadOnlyList<Game> Games, DateTimeOffset LoadedAt);

    private sealed record Game(StoreProduct Product, string Title, string EnglishTitle)
    {
        internal static Game? Parse(JsonElement item)
        {
            // Mobile and console games have no price here, and neither does anything EA doesn't sell in the user's region.
            if (EaApi.Object(item, "price").ValueKind != JsonValueKind.Object || EaApi.Text(item, "title")?.Trim() is not { Length: > 0 } title ||
                EaApi.Text(item, "slug") is not { } slug || EaApi.Text(item, "franchiseSlug") is not { } franchise) return null;
            var cover = EaApi.Text(EaApi.Object(item, "packArt"), "ar3X4");
            // The full-size cover is far larger than a search result needs.
            if (cover is not null) cover += (cover.Contains('?') ? "&" : "?") + "imwidth=200";
            return new Game(new StoreProduct(EaLauncherProvider.ProviderId, title, franchise + "/" + slug, cover),
                Normalize(title), Normalize(slug));
        }

        /// <summary>Lower is better; null does not match. The slug also finds games whose title is translated or uses Roman numerals.</summary>
        internal int? Rank(string text, string[] words)
        {
            if (Title == text || EnglishTitle == text) return 0;
            if (Title.StartsWith(text, StringComparison.Ordinal) || EnglishTitle.StartsWith(text, StringComparison.Ordinal)) return 1;
            var all = $" {Title} {EnglishTitle}";
            return words.All(word => all.Contains(HasWordStarts(word[0]) ? " " + word : word, StringComparison.Ordinal)) ? 2 : null;
        }
    }
}
