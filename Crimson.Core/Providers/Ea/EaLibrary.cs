using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Crimson.Resources;
using Serilog;

namespace Crimson.Providers.Ea;

public interface IEaRunningGame : IAsyncDisposable { Task Completion { get; } }
public interface IEaRuntime
{
    bool HasActiveSession => false;
    Task<IEaRunningGame> Start(EaSession session, EaOffer offer, EaInstalledGame installed, CancellationToken ct);
}

public sealed class EaLibrary : ILauncherLibrary, IGameDetailsSource
{
    private readonly EaAuthentication _auth;
    private readonly EaCatalog _catalog;
    private readonly EaInstalledStore _installed;
    private readonly IEaRuntime _runtime;
    private readonly ILogger _log;
    private readonly Func<string, bool> _hasOperation;
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource? _startup;
    private IEaRunningGame? _running;
    private string? _playing;
    private string? _starting;
    public string? LastLaunchError { get; private set; }
    public event Action<IEnumerable<LauncherGame>>? LibraryUpdated;
    public event Action<LauncherGame>? GameStatusUpdated;
    public event Action<string, string>? GameFailed;
    public event Action<string, bool>? RunningStateChanged;

    public EaLibrary(EaAuthentication auth, EaCatalog catalog, EaInstalledStore installed,
        IEaRuntime runtime, ILogger log, Func<string, bool>? hasOperation = null)
    {
        _auth = auth; _catalog = catalog; _installed = installed; _runtime = runtime; _log = log;
        _hasOperation = hasOperation ?? (_ => false);
        catalog.Changed += () => Notify(() => LibraryUpdated?.Invoke(Snapshot()));
        installed.Changed += id => NotifyGame(id);
        auth.StatusChanged += status =>
        {
            if (status is AuthenticationStatus.LoggedOut or AuthenticationStatus.LoginFailed)
                lock (_sync) _startup?.Cancel();
        };
    }

    public async Task<IEnumerable<LauncherGame>> GetLibraryData(bool forceUpdate = false)
    {
        await _installed.Load();
        await _catalog.Get(forceUpdate);
        var games = Snapshot();
        Notify(() => LibraryUpdated?.Invoke(games));
        return games;
    }

    private IReadOnlyList<LauncherGame> Snapshot() =>
        _auth.AuthenticationStatus != AuthenticationStatus.LoggedIn ? [] :
            _catalog.Snapshot?.Offers.Where(offer => offer.IsBaseGame).Select(ToGame).ToArray() ?? [];
    private EaOffer? Find(string nativeId) => _catalog.Snapshot?.Offers.FirstOrDefault(offer => offer.OfferId == nativeId && offer.IsBaseGame);
    private LauncherGame ToGame(EaOffer offer)
    {
        var installed = _installed.Find(offer.OfferId);
        return new LauncherGame
        {
            Id = new GameId(EaLauncherProvider.ProviderId, offer.OfferId),
            AppTitle = offer.Metadata?.Title ?? offer.Title,
            CoverImageUrl = offer.Metadata?.CoverImageUrl,
            LandscapeImageUrl = offer.Metadata?.LandscapeImageUrl,
            LogoImageUrl = offer.Metadata?.LogoImageUrl,
            CanInstall = offer.CanInstall,
            CanLaunch = installed is { NeedsRepair: false, SetupPending: false } && EaLaunch.Supports(offer.ContentId),
            LocalAppState = installed is null ? null : new LauncherInstallation(State(offer, installed), installed.InstallPath)
        };
    }
    private InstallState State(EaOffer offer, EaInstalledGame installed)
    {
        if (_playing == offer.OfferId) return InstallState.Playing;
        if (installed.NeedsRepair || installed.SetupPending) return InstallState.Broken;
        var hasUpdate = installed.Version.Length > 0 && offer.Version.Length > 0 && installed.Version != offer.Version;
        return hasUpdate ? InstallState.NeedUpdate : InstallState.Installed;
    }
    public LauncherGame? GetGameInfo(string appName) => Find(EaLauncherProvider.NativeId(appName)) is { } offer ? ToGame(offer) : null;
    public List<LauncherGame> GetDlcsForGame(string appName) { EaLauncherProvider.NativeId(appName); return []; }
    public string GetBaseGameAppName(string appName) { EaLauncherProvider.NativeId(appName); return appName; }
    public void InvalidateCache() => _catalog.Invalidate();
    public bool IsRunning(string appName)
    {
        var id = EaLauncherProvider.NativeId(appName);
        lock (_sync)
            if (_playing == id || _starting == id) return true;
        return _runtime.HasActiveSession;
    }
    public bool AllowsMultipleInstances(string appName) { EaLauncherProvider.NativeId(appName); return false; }
    public LauncherGameDetails? GetGameDetails(string appName)
    {
        var id = EaLauncherProvider.NativeId(appName);
        if (Find(id) is not { } offer) return null;
        var installed = _installed.Find(id);
        return new LauncherGameDetails(
            CoverImageUrl: offer.Metadata?.CoverImageUrl,
            LandscapeImageUrl: offer.Metadata?.LandscapeImageUrl,
            DeveloperName: offer.Metadata?.DeveloperName,
            Description: Description(offer),
            InstalledVersion: installed?.Version, LastUpdatedAt: installed?.InstalledAt,
            LogoImageUrl: offer.Metadata?.LogoImageUrl);
    }
    public Task<long?> GetGamePlaytimeSeconds(string appName, CancellationToken cancellationToken = default)
    {
        EaLauncherProvider.NativeId(appName);
        return Task.FromResult<long?>(null);
    }
    public async Task<StoreProductDetails?> GetStoreProductDetails(string appName, CancellationToken cancellationToken = default)
    {
        var generation = _auth.Generation;
        var offer = await _catalog.GetDetails(appName, cancellationToken);
        if (offer is null || generation != _auth.Generation) return null;
        var metadata = offer.Metadata;
        var images = new List<StoreProductImage>();
        if (metadata?.CoverImageUrl is { } cover) images.Add(new StoreProductImage { Type = "OfferImageTall", Url = cover });
        if (metadata?.LandscapeImageUrl is { } landscape) images.Add(new StoreProductImage { Type = "OfferImageWide", Url = landscape });
        images.AddRange(metadata?.Screenshots ?? []);
        return new StoreProductDetails
        {
            ProductName = metadata?.Title ?? offer.Title,
            WebsiteUrl = GetStorePageUri(appName)?.AbsoluteUri,
            DeveloperName = metadata?.DeveloperName,
            PublisherName = metadata?.PublisherName,
            ShortDescription = metadata?.ShortDescription,
            LongDescription = Description(offer),
            ReleaseDate = metadata?.ReleaseDate ??
                (DateTimeOffset.TryParse(offer.ReleaseDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
                    out var releaseDate) ? releaseDate : null),
            Images = images,
            Tags = metadata?.Tags ?? [],
            WindowsRequirements = metadata?.WindowsRequirements ?? []
        };
    }
    private static string? Description(EaOffer offer)
    {
        var description = offer.Metadata?.Description ?? offer.Metadata?.ShortDescription;
        if (EaLaunch.Supports(offer.ContentId)) return description;
        return string.IsNullOrEmpty(description) ? EaLaunch.CompatibilityNotice : description + "\n\n" + EaLaunch.CompatibilityNotice;
    }
    public Uri? GetStorePageUri(string appName) =>
        Find(EaLauncherProvider.NativeId(appName)) is { GameSlug.Length: > 0 } offer ? EaStore.ProductUri(offer.GameSlug) : null;

    public async Task<bool> LaunchApp(string appName)
    {
        var id = EaLauncherProvider.NativeId(appName);
        await _launchGate.WaitAsync();
        CancellationTokenSource? startup = null;
        try
        {
            LastLaunchError = null;
            if (_running is not null || _runtime.HasActiveSession) throw new EaLaunchException(UiStrings.EaCloseRunningClients);
            startup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            lock (_sync) { _startup = startup; _starting = id; }
            if (_hasOperation(appName)) throw new EaLaunchException(UiStrings.FinishOperationsBeforePlaying);
            var generation = _auth.Generation;
            var session = await _auth.RequireSession(startup.Token);
            var offer = await _catalog.RequireOffer(appName, startup.Token);
            await _installed.Load(startup.Token);
            var installed = _installed.Find(id) ?? throw new EaLaunchException(UiStrings.RepairRequired);
            EaLaunch.Resolve(offer, installed);
            if (_auth.Generation != generation) throw new OperationCanceledException("The EA account changed.");
            var running = await _runtime.Start(session, offer, installed, startup.Token);
            _running = running;
            lock (_sync) _playing = id;
            NotifyGame(id);
            Notify(() => RunningStateChanged?.Invoke(appName, true));
            _ = Observe(running, id);
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            LastLaunchError = error is EaLaunchException ? error.Message : UiStrings.EaLaunchFailed;
            _log.Warning("EA launch failed ({ErrorType})", error.GetType().Name);
            return false;
        }
        finally
        {
            // Cleared under _sync before disposal: a concurrent logout must never cancel a disposed source.
            lock (_sync) { _startup = null; _starting = null; }
            startup?.Dispose();
            _launchGate.Release();
        }
    }
    private async Task Observe(IEaRunningGame running, string id)
    {
        try { await running.Completion; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.Warning("EA game session failed ({ErrorType})", error.GetType().Name);
            Notify(() => GameFailed?.Invoke(new GameId(EaLauncherProvider.ProviderId, id).ToString(), UiStrings.EaLaunchFailed));
        }
        finally
        {
            try { await running.DisposeAsync(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _log.Warning("EA game session cleanup failed ({ErrorType})", error.GetType().Name);
            }
            await _launchGate.WaitAsync();
            try
            {
                if (ReferenceEquals(_running, running))
                {
                    _running = null;
                    lock (_sync) _playing = null;
                }
                NotifyGame(id);
                // IsRunning reports every EA game as running while a session is active, so every page that saw it
                // running must hear that it ended.
                var ended = (_catalog.Snapshot?.Offers.Where(offer => offer.IsBaseGame).Select(offer => offer.OfferId) ?? [])
                    .Append(id).Distinct(StringComparer.Ordinal).ToArray();
                foreach (var offerId in ended)
                    Notify(() => RunningStateChanged?.Invoke(new GameId(EaLauncherProvider.ProviderId, offerId).ToString(), false));
            }
            finally { _launchGate.Release(); }
        }
    }
    private void NotifyGame(string id)
    {
        if (_auth.AuthenticationStatus == AuthenticationStatus.LoggedIn && Find(id) is { } offer)
            Notify(() => GameStatusUpdated?.Invoke(ToGame(offer)));
    }
    private void Notify(Action observer)
    {
        try { observer(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.Warning("EA library observer failed ({ErrorType})", error.GetType().Name);
        }
    }
}
