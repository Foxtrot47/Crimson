using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;

namespace Crimson.Providers.Ea;

public sealed class EaCatalog(
    EaAuthentication auth, EaApi api, string providerRoot, ICredentialProtector protector, Serilog.ILogger? logger = null)
{
    // Matches the Epic and Ubisoft library staleness window.
    private static readonly TimeSpan s_refreshInterval = TimeSpan.FromMinutes(20);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly EaMetadata _metadata = new(api, logger);
    private volatile EaCatalogSnapshot? _snapshot;
    // Counted, so an invalidation that arrives while a refresh is on its way is not answered by it.
    private int _invalidations;
    private int _handledInvalidations;
    private string? _heldEmptyReplyFor;
    private long _metadataClearedAt;
    private long _metadataRetryAt;
    private int _backgroundRefresh;
    public event Action? Changed;
    public EaCatalogSnapshot? Snapshot =>
        _snapshot is { } snapshot && snapshot.UserId == auth.Session?.Identity.UserId ? snapshot : null;

    /// <summary>How long store details stay missing after EA failed to send them.</summary>
    internal TimeSpan MetadataRetryInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most recent background refresh, so tests can observe its outcome.</summary>
    internal Task BackgroundRefresh { get; private set; } = Task.CompletedTask;

    public void Invalidate() => Interlocked.Increment(ref _invalidations);
    private bool IsInvalidated => Volatile.Read(ref _invalidations) != Volatile.Read(ref _handledInvalidations);

    /// <summary>Drops the cached store details: the next lookup fetches metadata and screenshots again.</summary>
    public void ClearMetadata()
    {
        Interlocked.Exchange(ref _metadataClearedAt, DateTimeOffset.UtcNow.UtcTicks);
        Interlocked.Exchange(ref _metadataRetryAt, 0);
    }

    /// <summary>
    /// A cached library (in memory or on disk) is returned at once; when stale it is refreshed in the background and
    /// published through <see cref="Changed"/>. Only a missing, invalidated or forced library waits on EA.
    /// </summary>
    public async Task<EaCatalogSnapshot> GetAsync(bool force = false, CancellationToken ct = default)
    {
        var locale = EaMetadata.CurrentLocale;
        // A refresh in progress holds _gate; the library already in memory never waits for it.
        if (!force && !IsInvalidated && Snapshot is { } current)
        {
            ct.ThrowIfCancellationRequested();
            if (NeedsRefresh(current, locale)) RefreshInBackground(current.UserId, auth.Generation, locale);
            return current;
        }
        EaSession session;
        int generation;
        EaCatalogSnapshot snapshot;
        bool changed;
        var stale = false;
        await _gate.WaitAsync(ct);
        try
        {
            session = await auth.RequireSessionAsync(ct);
            generation = auth.Generation;
            var cached = Snapshot ?? await ReadCacheAsync(session, ct);
            if (cached is not null && !force && !IsInvalidated)
            {
                snapshot = cached;
                stale = NeedsRefresh(cached, locale);
            }
            else snapshot = await RefreshAsync(session, generation, cached, force, locale, ct);
            RequireCurrent(session, generation);
            changed = !ReferenceEquals(_snapshot, snapshot);
            _snapshot = snapshot;
        }
        finally { _gate.Release(); }
        if (changed) Changed?.Invoke();
        if (stale) RefreshInBackground(session.Identity.UserId, generation, locale);
        return snapshot;
    }

    public async Task<EaOffer> RequireOfferAsync(string appName, CancellationToken ct = default)
    {
        var id = EaLauncherProvider.NativeId(appName);
        return (await GetAsync(ct: ct)).Offers.FirstOrDefault(offer => offer.OfferId == id)
            ?? throw new EaAuthException("An active entitlement is required for this EA game.");
    }

    public async Task<EaOffer?> GetDetailsAsync(string appName, CancellationToken ct = default)
    {
        var id = EaLauncherProvider.NativeId(appName);
        var generation = auth.Generation;
        EaSession session;
        EaOffer offer;
        await _gate.WaitAsync(ct);
        try
        {
            if (FindBaseGame(id) is not { } found || auth.Session is not { } current) return null;
            RequireCurrent(current, generation);
            (session, offer) = (current, found);
        }
        finally { _gate.Release(); }
        var metadata = MetadataOf(offer);
        if (string.IsNullOrWhiteSpace(offer.GameSlug) || metadata.ScreenshotsCheckedAt is { } checkedAt && !IsOutdated(checkedAt))
            return offer;
        // Fetched without the gate: a slow page must not hold up the library or other games.
        var screenshots = await _metadata.GetScreenshotsAsync(offer.GameSlug, metadata.Locale, ct);
        await _gate.WaitAsync(ct);
        try
        {
            RequireCurrent(session, generation);
            if (Snapshot is not { } snapshot || FindBaseGame(id) is not { } latest) return null;
            var latestMetadata = MetadataOf(latest);
            // The request failed and the next visit tries again, or the library switched to another language meanwhile.
            if (screenshots is null || latestMetadata.Locale != metadata.Locale) return latest;
            var updated = latest with
            {
                Metadata = latestMetadata with { Screenshots = screenshots, ScreenshotsCheckedAt = DateTimeOffset.UtcNow }
            };
            snapshot = snapshot with { Offers = snapshot.Offers.Select(item => item.OfferId == id ? updated : item).ToArray() };
            await SaveAsync(session, snapshot, ct);
            RequireCurrent(session, generation);
            _snapshot = snapshot;
            return updated;
        }
        finally { _gate.Release(); }
    }

    private EaOffer? FindBaseGame(string id) => Snapshot?.Offers.FirstOrDefault(offer => offer.OfferId == id && offer.IsBaseGame);
    private static EaGameMetadata MetadataOf(EaOffer offer) => offer.Metadata ?? new EaGameMetadata { Locale = EaMetadata.CurrentLocale };

    // Called under _gate. Returns the given snapshot when nothing changed.
    private async Task<EaCatalogSnapshot> RefreshAsync(EaSession session, int generation, EaCatalogSnapshot? snapshot,
        bool force, string locale, CancellationToken ct)
    {
        var original = snapshot;
        if (force || IsInvalidated || snapshot is null || IsExpired(snapshot.RefreshedAt))
            snapshot = await RefreshOffersAsync(session, generation, snapshot, force, ct);
        if (force || NeedsMetadata(snapshot, locale))
            snapshot = await RefreshMetadataAsync(snapshot, locale, ct);
        RequireCurrent(session, generation);
        if (!ReferenceEquals(snapshot, original))
        {
            await SaveAsync(session, snapshot, ct);
            RequireCurrent(session, generation);
        }
        return snapshot;
    }

    private async Task<EaCatalogSnapshot> RefreshOffersAsync(EaSession session, int generation, EaCatalogSnapshot? cached,
        bool force, CancellationToken ct)
    {
        EaCatalogSnapshot fresh;
        var invalidations = Volatile.Read(ref _invalidations);
        try
        {
            fresh = await (cached is null ? api.GetFirstCatalogAsync(session, ct) : api.GetCatalogAsync(session, ct));
            RequireCurrent(session, generation);
        }
        catch (Exception error) when (!force && cached is not null && !ct.IsCancellationRequested && IsServiceFailure(error))
        {
            // An unreachable or degraded service must not erase a previously fetched library.
            logger?.Warning("EA: library refresh failed, keeping the cached library ({ErrorType})", error.GetType().Name);
            return cached;
        }
        // An empty reply after a non-empty library may be a degraded service reply. Keep the library and its
        // file until a second consecutive empty reply confirms it.
        if (fresh.Offers.Count == 0 && cached is { Offers.Count: > 0 } && _heldEmptyReplyFor != session.Identity.UserId)
        {
            _heldEmptyReplyFor = session.Identity.UserId;
            logger?.Warning("EA: ignoring an empty entitlement reply until a second one confirms it");
            return cached;
        }
        _heldEmptyReplyFor = null;
        Volatile.Write(ref _handledInvalidations, invalidations);
        var previous = cached?.Offers.ToDictionary(offer => offer.OfferId, StringComparer.Ordinal);
        return fresh with
        {
            Offers = fresh.Offers.Select(offer => offer with
            {
                Metadata = previous?.GetValueOrDefault(offer.OfferId)?.Metadata
            }).ToArray(),
            MetadataLocale = cached?.MetadataLocale
        };
    }

    private async Task<EaCatalogSnapshot> RefreshMetadataAsync(EaCatalogSnapshot snapshot, string locale, CancellationToken ct)
    {
        var (metadata, isComplete) = await _metadata.GetOffersAsync(snapshot.Offers, locale, ct);
        if (!isComplete)
        {
            // Not marked as checked, so the missing details are asked for again soon instead of at the next regular refresh.
            Interlocked.Exchange(ref _metadataRetryAt, (DateTimeOffset.UtcNow + MetadataRetryInterval).UtcTicks);
            if (metadata.Count == 0) return snapshot;
        }
        return snapshot with
        {
            MetadataLocale = isComplete ? locale : snapshot.MetadataLocale,
            MetadataCheckedAt = isComplete ? DateTimeOffset.UtcNow : snapshot.MetadataCheckedAt,
            Offers = snapshot.Offers.Select(offer => metadata.TryGetValue(offer.OfferId, out var details)
                ? offer with { Metadata = Merge(details, offer.Metadata) }
                : offer).ToArray()
        };
    }

    private static EaGameMetadata Merge(EaGameMetadata details, EaGameMetadata? previous)
    {
        var sameLocale = previous?.Locale == details.Locale ? previous : null;
        return details with
        {
            CoverImageUrl = details.CoverImageUrl ?? previous?.CoverImageUrl,
            LandscapeImageUrl = details.LandscapeImageUrl ?? previous?.LandscapeImageUrl,
            Screenshots = sameLocale?.Screenshots ?? [],
            ScreenshotsCheckedAt = sameLocale?.ScreenshotsCheckedAt
        };
    }

    private void RefreshInBackground(string userId, int generation, string locale)
    {
        if (Interlocked.Exchange(ref _backgroundRefresh, 1) != 0) return;
        BackgroundRefresh = Task.Run(async () =>
        {
            try { await RefreshStaleAsync(userId, generation, locale); }
            catch (OperationCanceledException) when (generation != auth.Generation)
            {
                // The account changed; its own load replaces this library.
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                logger?.Warning("EA: library refresh failed, showing the cached library ({ErrorType})", error.GetType().Name);
            }
            finally { Interlocked.Exchange(ref _backgroundRefresh, 0); }
        });
    }

    private async Task RefreshStaleAsync(string userId, int generation, string locale)
    {
        var session = await auth.RequireSessionAsync();
        if (session.Identity.UserId != userId || generation != auth.Generation) return;
        bool changed;
        await _gate.WaitAsync();
        try
        {
            if (Snapshot is not { } snapshot || !IsInvalidated && !NeedsRefresh(snapshot, locale)) return;
            var refreshed = await RefreshAsync(session, generation, snapshot, force: false, locale, CancellationToken.None);
            changed = !ReferenceEquals(_snapshot, refreshed);
            _snapshot = refreshed;
        }
        finally { _gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    private async Task<EaCatalogSnapshot?> ReadCacheAsync(EaSession session, CancellationToken ct)
    {
        var file = CacheFile(session.Identity.UserId);
        if (!File.Exists(file)) return null;
        try
        {
            var snapshot = JsonSerializer.Deserialize(protector.Unprotect(await File.ReadAllTextAsync(file, ct)),
                EaJsonContext.Default.EaCatalogSnapshot);
            return snapshot?.UserId == session.Identity.UserId ? snapshot : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
            or FormatException or JsonException)
        {
            return null;
        }
    }

    private async Task SaveAsync(EaSession session, EaCatalogSnapshot snapshot, CancellationToken ct)
    {
        try
        {
            await EaFile.WriteAtomicAsync(CacheFile(session.Identity.UserId),
                protector.Protect(JsonSerializer.Serialize(snapshot, EaJsonContext.Default.EaCatalogSnapshot)), ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The library stays usable in memory; the next refresh writes again.
            logger?.Warning("EA: library cache could not be saved ({ErrorType})", error.GetType().Name);
        }
    }

    private static bool IsServiceFailure(Exception error) =>
        error is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException &&
        error is not EaApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };
    private static bool IsExpired(DateTimeOffset at) => DateTimeOffset.UtcNow - at > s_refreshInterval;
    private bool NeedsRefresh(EaCatalogSnapshot snapshot, string locale) =>
        IsExpired(snapshot.RefreshedAt) || NeedsMetadata(snapshot, locale);
    private bool NeedsMetadata(EaCatalogSnapshot snapshot, string locale) =>
        (snapshot.MetadataLocale != locale || snapshot.MetadataCheckedAt is not { } checkedAt || IsOutdated(checkedAt)) &&
        DateTimeOffset.UtcNow.UtcTicks >= Interlocked.Read(ref _metadataRetryAt);
    // Store details expire with the library and whenever the store cache is cleared.
    private bool IsOutdated(DateTimeOffset checkedAt) =>
        IsExpired(checkedAt) || checkedAt.UtcTicks <= Interlocked.Read(ref _metadataClearedAt);
    private string CacheFile(string userId) => Path.Combine(providerRoot, "library",
        ProviderDataPaths.GameFileKey(new GameId(EaLauncherProvider.ProviderId, userId)) + ".dat");
    private void RequireCurrent(EaSession session, int generation)
    {
        if (generation != auth.Generation || auth.Session?.Identity.UserId != session.Identity.UserId)
            throw new OperationCanceledException("The EA account changed.");
    }
}
