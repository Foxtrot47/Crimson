using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Models;
using Crimson.Resources;
using Crimson.Utils;
using Polly;

namespace Crimson.Providers.Ea;

public sealed class EaApiException(HttpStatusCode status, bool requiresSignIn = false)
    : HttpRequestException($"EA request failed (HTTP {(int)status}).", null, status)
{
    public bool RequiresSignIn { get; } = requiresSignIn;
}

public sealed record EaIdentity(
    string UserId, string DisplayName, string PersonaId, string Country, string GeoCountry,
    bool IsUnderage, bool IsSubscriber, string SubscriberLevel, bool IsSteamSubscriber);

public sealed record EaSession(EaTokenSet Tokens, EaIdentity Identity)
{
    public override string ToString() => "EA session";
}

public sealed record EaOffer
{
    public required string OfferId { get; init; }
    public required string Title { get; init; }
    public string ContentId { get; init; } = "";
    public string MasterTitleId { get; init; } = "";
    public string DisplayType { get; init; } = "";
    public string Platform { get; init; } = "";
    public string PackageType { get; init; } = "";
    public string ManifestPath { get; init; } = "__Installer/installerdata.xml";
    public string InstallationDirectory { get; init; } = "";
    public string GameSlug { get; init; } = "";
    public string Version { get; init; } = "";
    public string MultiplayerId { get; init; } = "";
    public string ReleaseDate { get; init; } = "";
    /// <summary>EA's <c>saveFileCriteria</c> XML; empty when the game has no cloud saves.</summary>
    public string CloudSaveCriteria { get; init; } = "";
    public IReadOnlyList<string> Locales { get; init; } = [];
    public EaGameMetadata? Metadata { get; init; }
    public bool Downloadable { get; init; }
    /// <summary>Another owned offer took this one's place, such as a later edition. Only shown while it is installed.</summary>
    public bool IsReplaced { get; init; }
    public bool IsBaseGame => DisplayType is "FullGame" or "Game Only";
    public bool IsAddon => DisplayType is "Addon" or "Expansion";
    /// <summary>
    /// EA also lists in-game unlocks, trials, betas and internal test items as full games. Those have no download or no store page.
    /// Partner games such as Rainbow Six Siege come as a product key and a browser download (<c>Unpacked</c>), which Crimson cannot install.
    /// Saved metadata counts as a store page, so one incomplete reply does not hide a game.
    /// </summary>
    public bool IsStoreGame => IsBaseGame && !IsReplaced && CanInstall && (GameSlug.Length > 0 || Metadata is not null);
    /// <summary>Trial and EA Play offers mark their content ID with <c>_oa</c> but download the full game's package.</summary>
    public string PackageContentId => ContentId.EndsWith("_oa", StringComparison.Ordinal) ? ContentId[..^3] : ContentId;
    /// <summary>
    /// Add-ons qualify when they unpack into the game's own folder. The others name a folder inside it, like Battlefield 3's expansions,
    /// whose maps the game's package already contains.
    /// </summary>
    public bool CanInstall => (IsBaseGame || IsAddon && InstallationDirectory is "\\" or "/") && Downloadable &&
        (Platform is "PC" or "PCWIN" or "Windows") && (PackageType is "DownloadInPlace" or "DiP" or "DIP" or "Download-in-Place");
}

public sealed record EaCatalogSnapshot(
    string UserId, DateTimeOffset RefreshedAt, IReadOnlyList<EaOffer> Offers,
    string? MetadataLocale = null, DateTimeOffset? MetadataCheckedAt = null);
public sealed record EaDownloadDescriptor(Uri Uri, long ArchiveSize)
{
    public override string ToString() => "EA download descriptor";
}

public sealed class EaApi(HttpClient http)
{
    private readonly ResiliencePipeline _retry = ConnectionRetry.Create(IsConnectionFailure);
    internal TimeSpan RetryDelay { init => _retry = ConnectionRetry.Create(IsConnectionFailure, value); }

    public const string UserAgent = "EA app/13.809.0.6322 Windows/10";
    public const string GraphQlEndpoint = "https://service-aggregation-layer.juno.ea.com/graphql";
    internal const string CurrentUserQuery = """
        query getCurrentUser {
          requestCountry
          me {
            userId country isUnderage isBanned
            personas { psd displayName name namespaceName }
            highestOrRecentSubscription { level status }
            subscriptions(status: ACTIVE, storefronts: [STEAM, EPIC]) { platform status }
          }
        }
        """;
    internal const string EntitlementsQuery = """
        query getLegacyEntitlements($limit: Int, $next: String, $storeFronts: [UserLegacyEntitlementStorefront!]!) {
          me {
            legacyEntitlements(paging: {limit: $limit, next: $next}, storefronts: $storeFronts, status: [ACTIVE, DISABLED]) {
              next
              items { productId status entitlementType externalType isSubscriptionExpired }
            }
          }
        }
        """;
    internal const string CatalogQuery = """
        query getLegacyCatalogDefs($offerIds: [String!]!, $locale: Locale) {
          legacyOffers(offerIds: $offerIds, locale: $locale) {
            offerId: id contentId primaryMasterTitleId displayName displayType basePlatform softwarePlatform
            isDownloadable downloadPackageType installationDirectory dipManifestRelativePath
            softwareLocales multiplayerId releaseDate suppressedOfferIds cloudSaveConfigurationOverride
            downloads { gameVersion version }
          }
          gameProducts(offerIds: $offerIds, locale: $locale) {
            items { name originOfferId gameSlug baseItem { title baseGameSlug } }
          }
        }
        """;
    internal const string DownloadQuery = """
        query JitUrlRequest($offerId: String!) {
          jitUrl: downloadUrl(offerId: $offerId) { url archiveSize }
        }
        """;

    public async Task<EaTokenSet> ExchangeTokenAsync(
        IReadOnlyList<KeyValuePair<string, string>> form, EaTokenSet? previous, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, EaOAuth.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new EaApiException(response.StatusCode, response.StatusCode == HttpStatusCode.Unauthorized ||
                response.StatusCode == HttpStatusCode.BadRequest && await IsRejectedGrantAsync(response, ct));
        }
        using var json = await ReadJsonAsync(response, ct);
        return EaTokenSet.FromResponse(json.RootElement, DateTimeOffset.UtcNow, previous);
    }

    private static async Task<bool> IsRejectedGrantAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var error = await ReadJsonAsync(response, ct);
            return Text(error.RootElement, "error") is "invalid_grant" or "invalid_token";
        }
        catch (JsonException)
        {
            // A proxy's error page says nothing about the account.
            return false;
        }
    }

    public async Task<EaIdentity> GetIdentityAsync(string accessToken, CancellationToken ct)
    {
        var data = await GraphQlAsync(accessToken, CurrentUserQuery, null, ct);
        var me = Object(data, "me");
        if (Boolean(me, "isBanned")) throw new EaAuthException("This EA account is unavailable.");
        var id = Text(me, "userId");
        if (string.IsNullOrEmpty(id)) throw new InvalidDataException("EA returned no account identity.");
        var persona = Array(me, "personas").FirstOrDefault(item => Text(item, "namespaceName") == "cem_ea_id");
        var subscription = Object(me, "highestOrRecentSubscription");
        return new EaIdentity(id, Text(persona, "displayName") ?? Text(persona, "name") ?? "",
            Text(persona, "psd") ?? "", Text(me, "country") ?? "", Text(data, "requestCountry") ?? "",
            Boolean(me, "isUnderage"), Text(subscription, "status") == "ACTIVE",
            Text(subscription, "level") ?? "0",
            Array(me, "subscriptions").Any(item => Text(item, "platform") == "STEAM" && Text(item, "status") == "ACTIVE"));
    }

    /// <summary>For a caller with no saved library to fall back on, which waits for EA to be reachable again.</summary>
    internal Task<EaCatalogSnapshot> GetFirstCatalogAsync(EaSession session, CancellationToken ct) =>
        _retry.ExecuteAsync(async token => await GetCatalogAsync(session, token), ct).AsTask();

    public async Task<EaCatalogSnapshot> GetCatalogAsync(EaSession session, CancellationToken ct)
    {
        var active = (await GetEntitlementsAsync(session, ct)).Where(item => Text(item, "status") == "ACTIVE" &&
            !Boolean(item, "isSubscriptionExpired") && !string.IsNullOrEmpty(Text(item, "productId"))).ToArray();
        var ids = active.Select(item => Text(item, "productId")!).Distinct(StringComparer.Ordinal).ToArray();
        var batches = await GetCatalogBatchesAsync(session, ids, ct);
        var offers = IndexBy(batches.SelectMany(data => RequiredArray(data, "legacyOffers")), "offerId");
        var products = IndexBy(batches.SelectMany(data => RequiredArray(Object(data, "gameProducts"), "items")), "originOfferId");
        var suppressed = SuppressedOffers(active, offers);
        return new EaCatalogSnapshot(session.Identity.UserId, DateTimeOffset.UtcNow,
            ids.Where(offers.ContainsKey)
                .Select(id => ToOffer(id, offers[id], products.GetValueOrDefault(id)) with { IsReplaced = suppressed.Contains(id) }).ToArray());
    }

    private async Task<List<JsonElement>> GetEntitlementsAsync(EaSession session, CancellationToken ct)
    {
        var entitlements = new List<JsonElement>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var data = await GraphQlAsync(session.Tokens.AccessToken, EntitlementsQuery, writer =>
            {
                writer.WriteNumber("limit", 100);
                writer.WriteString("next", cursor);
                writer.WriteStartArray("storeFronts");
                foreach (var store in new[] { "EA", "EPIC", "STEAM" }) writer.WriteStringValue(store);
                writer.WriteEndArray();
            }, ct);
            var page = Object(Object(data, "me"), "legacyEntitlements");
            entitlements.AddRange(RequiredArray(page, "items"));
            cursor = Text(page, "next");
            if (cursor is not null && (!cursors.Add(cursor) || cursors.Count > 1000))
                throw new InvalidDataException("EA returned a repeated entitlement cursor.");
        } while (!string.IsNullOrEmpty(cursor));
        return entitlements;
    }

    private async Task<JsonElement[]> GetCatalogBatchesAsync(EaSession session, string[] ids, CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(3);
        return await Task.WhenAll(ids.Chunk(16).Select(async batch =>
        {
            await gate.WaitAsync(ct);
            try
            {
                return await GraphQlAsync(session.Tokens.AccessToken, CatalogQuery, writer =>
                {
                    writer.WriteString("locale", "DEFAULT");
                    writer.WriteStartArray("offerIds");
                    foreach (var id in batch) writer.WriteStringValue(id);
                    writer.WriteEndArray();
                }, ct);
            }
            finally { gate.Release(); }
        }));
    }

    private static Dictionary<string, JsonElement> IndexBy(IEnumerable<JsonElement> items, string name) =>
        items.Where(item => Text(item, name) is not null)
            .GroupBy(item => Text(item, name)!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    /// <summary>Offers replaced by another owned one. Entitlements linked from other stores replace nothing.</summary>
    private static HashSet<string> SuppressedOffers(IEnumerable<JsonElement> active, Dictionary<string, JsonElement> offers)
    {
        var suppressed = new HashSet<string>(StringComparer.Ordinal) { "OFB-EAST:109551057" };
        foreach (var entitlement in active)
        {
            if (Text(entitlement, "externalType") is "STEAM" or "EPIC" or "MICROSOFT" ||
                !offers.TryGetValue(Text(entitlement, "productId")!, out var offer)) continue;
            if (Text(offer, "displayType") is "FullGame" or "Game Only" &&
                Text(entitlement, "entitlementType") != "ORIGIN_DOWNLOAD") continue;
            suppressed.UnionWith(Strings(offer, "suppressedOfferIds"));
        }
        return suppressed;
    }

    private static EaOffer ToOffer(string id, JsonElement raw, JsonElement product)
    {
        var download = Array(raw, "downloads").FirstOrDefault();
        return new EaOffer
        {
            OfferId = id,
            Title = Text(Object(product, "baseItem"), "title") ?? Text(product, "name") ?? Text(raw, "displayName") ?? id,
            ContentId = Text(raw, "contentId") ?? "",
            MasterTitleId = Text(raw, "primaryMasterTitleId") ?? "",
            DisplayType = Text(raw, "displayType") ?? "",
            Platform = Text(raw, "softwarePlatform") ?? Text(raw, "basePlatform") ?? "",
            PackageType = Text(raw, "downloadPackageType") ?? "",
            Downloadable = Boolean(raw, "isDownloadable"),
            ManifestPath = Text(raw, "dipManifestRelativePath") ?? "__Installer/installerdata.xml",
            InstallationDirectory = Text(raw, "installationDirectory") ?? "",
            GameSlug = Text(product, "gameSlug") ?? "",
            Locales = Strings(raw, "softwareLocales"),
            Version = Text(download, "gameVersion") ?? Text(download, "version") ?? "",
            MultiplayerId = Text(raw, "multiplayerId") ?? "",
            ReleaseDate = Text(raw, "releaseDate") ?? "",
            CloudSaveCriteria = Text(raw, "cloudSaveConfigurationOverride") ?? ""
        };
    }

    public async Task<EaDownloadDescriptor> GetDownloadAsync(EaSession session, string offerId, CancellationToken ct)
    {
        JsonElement data;
        try
        {
            data = await _retry.ExecuteAsync(async token => await GraphQlAsync(session.Tokens.AccessToken, DownloadQuery,
                writer => writer.WriteString("offerId", offerId), token), ct);
        }
        catch (EaApiException error) when (error.StatusCode == HttpStatusCode.Forbidden)
        {
            // Owned but withdrawn, such as a pre-order offer that a later one replaced.
            throw new EaOperationException(new OperationFailure(OperationFailureKind.Manifest, "ea_not_downloadable",
                UiStrings.EaNoLongerOffersThisGameForDownload, UiStrings.PleaseTryAgain, false));
        }
        var raw = Object(data, "jitUrl");
        if (!Uri.TryCreate(Text(raw, "url"), UriKind.Absolute, out var uri) ||
            !EaContentPolicy.IsDownloadUri(uri) || !raw.TryGetProperty("archiveSize", out var size) ||
            size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var bytes) || bytes <= 0)
            throw new InvalidDataException("EA returned an invalid package descriptor.");
        return new EaDownloadDescriptor(uri, bytes);
    }

    /// <summary>A fresh one-use code that signs the account in to a game's own online service.</summary>
    public async Task<string> GetGameAuthCodeAsync(EaSession session, string clientId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            EaOAuth.AuthBase + "/connect/auth?client_id=" + Uri.EscapeDataString(clientId) +
            "&release_type=prod&response_type=code&access_token=" + Uri.EscapeDataString(session.Tokens.AccessToken));
        using var response = await SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.Found || response.Headers.Location is not { } location)
            throw new EaApiException(response.StatusCode, response.StatusCode == HttpStatusCode.Unauthorized);
        var uri = location.IsAbsoluteUri ? location : new Uri(new Uri(EaOAuth.AuthBase), location);
        var parameters = EaOAuth.ResponseParameters(uri);
        var codes = parameters.Where(pair => pair.Name == "code").ToArray();
        if (parameters.Any(pair => pair.Name == "error") || codes.Length != 1 || string.IsNullOrEmpty(codes[0].Value))
            throw new EaAuthException("EA returned no game authorization code.");
        return codes[0].Value;
    }

    internal async Task<JsonElement> GraphQlAsync(string? accessToken, string query, Action<Utf8JsonWriter>? variables,
        CancellationToken ct, string endpoint = GraphQlEndpoint)
    {
        using var body = new MemoryStream();
        using (var writer = new Utf8JsonWriter(body))
        {
            writer.WriteStartObject();
            writer.WriteString("query", query);
            writer.WriteStartObject("variables");
            variables?.Invoke(writer);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body.ToArray()) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (accessToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new EaApiException(response.StatusCode, response.StatusCode == HttpStatusCode.Unauthorized);
        using var json = await ReadJsonAsync(response, ct);
        if (json.RootElement.TryGetProperty("errors", out var errors) &&
            errors.ValueKind is not JsonValueKind.Null && (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0))
            throw IsForbidden(errors) ? new EaApiException(HttpStatusCode.Forbidden) : new InvalidDataException("EA returned a GraphQL error.");
        if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("EA returned no GraphQL data.");
        return data.Clone();
    }

    /// <summary>Reads a page of EA's website data, without the account.</summary>
    internal async Task<JsonElement> GetPublicJsonAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new EaApiException(response.StatusCode);
        using var json = await ReadJsonAsync(response, ct);
        return json.RootElement.ValueKind == JsonValueKind.Object
            ? json.RootElement.Clone() : throw new InvalidDataException("EA returned invalid website data.");
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        try { return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException) { throw new HttpRequestException("The EA service could not be reached."); }
    }

    /// <summary>EA was not reached or is overloaded. A request that ran into the client's timeout has waited long enough.</summary>
    private static bool IsConnectionFailure(Exception error) => error is HttpRequestException
    {
        StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
    };

    private static bool IsForbidden(JsonElement errors) => errors.ValueKind == JsonValueKind.Array &&
        errors.EnumerateArray().Any(error => Text(Object(error, "extensions"), "code") == "FORBIDDEN");

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, ct);
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
    }

    /// <summary>Null when the field is missing or empty, so an empty one never hides a fallback.</summary>
    internal static string? Text(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        return string.IsNullOrEmpty(text) ? null : text;
    }
    internal static bool Boolean(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    internal static JsonElement Object(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
    internal static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : [];
    private static IEnumerable<JsonElement> RequiredArray(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray() : throw new InvalidDataException("EA returned invalid catalog data.");
    private static string[] Strings(JsonElement element, string name) =>
        Array(element, name).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray();
}
