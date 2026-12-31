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
    /// <summary>Whether this build has everything the title needs to start.</summary>
    bool CanStart(EaTitle title) => true;
    /// <param name="battlelogArguments">Battlelog's join parameters, or null to open the game itself.</param>
    Task<IEaRunningGame> StartAsync(EaSession session, EaOffer offer, EaInstalledGame installed, string? battlelogArguments, CancellationToken ct);
}

public sealed class EaLibrary : ILauncherLibrary, IGameDetailsSource, IGameCloudSaves
{
    private static readonly TimeSpan s_startupLimit = TimeSpan.FromMinutes(2);
    private readonly EaAuthentication _auth;
    private readonly EaCatalog _catalog;
    private readonly EaInstalledStore _installed;
    private readonly IEaRuntime _runtime;
    private readonly ILogger _log;
    private readonly Func<string, bool> _hasOperation;
    private readonly EaCloudSaves? _cloudSaves;
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource? _startup;
    private IEaRunningGame? _running;
    private string? _playing;
    private string? _starting;
    private readonly Dictionary<string, (EaInstalledGame Installed, EaTitle? Title)> _detected = new(StringComparer.Ordinal);
    public string? LastLaunchError { get; private set; }
    public event Action<IEnumerable<LauncherGame>>? LibraryUpdated;
    public event Action<LauncherGame>? GameStatusUpdated;
    public event Action<string, string>? GameFailed;
    public event Action<string, bool>? RunningStateChanged;
    public event Action<string, CloudSaveSyncStatus>? SyncStatusChanged;

    public EaLibrary(EaAuthentication auth, EaCatalog catalog, EaInstalledStore installed,
        IEaRuntime runtime, ILogger log, Func<string, bool>? hasOperation = null, EaCloudSaves? cloudSaves = null)
    {
        _auth = auth; _catalog = catalog; _installed = installed; _runtime = runtime; _log = log;
        _hasOperation = hasOperation ?? (_ => false);
        _cloudSaves = cloudSaves;
        if (cloudSaves is not null) cloudSaves.SyncStatusChanged += (app, status) => SyncStatusChanged?.Invoke(app, status);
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
        await _installed.LoadAsync();
        await _catalog.GetAsync(forceUpdate);
        var games = Snapshot();
        Notify(() => LibraryUpdated?.Invoke(games));
        return games;
    }

    private IReadOnlyList<LauncherGame> Snapshot() =>
        _auth.AuthenticationStatus != AuthenticationStatus.LoggedIn ? [] :
            _catalog.Snapshot?.Offers.Where(IsListed).Select(ToGame).ToArray() ?? [];
    // Whatever is installed stays listed, so it can still be uninstalled.
    private bool IsListed(EaOffer offer) => offer.IsStoreGame || offer.IsBaseGame && _installed.Find(offer.OfferId) is not null;
    private EaOffer? Find(string nativeId) => _catalog.Snapshot?.Offers.FirstOrDefault(offer => offer.OfferId == nativeId && offer.IsBaseGame);
    private EaOffer? FindGameOrAddon(string nativeId) =>
        _catalog.Snapshot?.Offers.FirstOrDefault(offer => offer.OfferId == nativeId && (offer.IsBaseGame || offer.IsAddon));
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
            StoreFolderName = offer.IsBaseGame && offer.InstallationDirectory.Trim('\\', '/', ' ') is { Length: > 0 } folder ? folder : null,
            IsDownloadableContent = offer.IsAddon,
            IsIncludedInGame = offer.IsAddon && !offer.CanInstall,
            CanInstall = offer.CanInstall,
            CanLaunch = installed is { NeedsRepair: false, SetupPending: false } && CanStart(offer),
            // A half-installed add-on counts as not installed, so choosing it again finishes it.
            LocalAppState = installed is null || offer.IsAddon && installed.InstallPending ? null
                : new LauncherInstallation(State(offer, installed), installed.InstallPath)
        };
    }
    /// <summary>A game that is not listed counts as startable until its installation shows otherwise.</summary>
    private bool CanStart(EaOffer offer)
    {
        if (EaTitles.Find(offer.ContentId) is { } listed) return _runtime.CanStart(listed);
        return _installed.Find(offer.OfferId) is not { NeedsRepair: false, SetupPending: false } installed || Detect(offer, installed) is not null;
    }
    /// <summary>Reads the installation once per installed-game record, which every install, update, repair and move replaces.</summary>
    private EaTitle? Detect(EaOffer offer, EaInstalledGame installed)
    {
        lock (_sync)
            if (_detected.TryGetValue(offer.OfferId, out var known) && ReferenceEquals(known.Installed, installed)) return known.Title;
        var title = EaLaunch.FindTitle(offer, installed);
        lock (_sync) _detected[offer.OfferId] = (installed, title);
        return title;
    }
    private string? LaunchNotice(EaOffer offer) => !CanStart(offer) ? UiStrings.EaLaunchNotSupported
        : EaTitles.Find(offer.ContentId) is { Untested: false } ? null : UiStrings.EaLaunchUntested;
    private InstallState State(EaOffer offer, EaInstalledGame installed)
    {
        if (_playing == offer.OfferId) return InstallState.Playing;
        if (installed.NeedsRepair || installed.SetupPending) return InstallState.Broken;
        var hasUpdate = installed.Version.Length > 0 && offer.Version.Length > 0 && installed.Version != offer.Version;
        return hasUpdate ? InstallState.NeedUpdate : InstallState.Installed;
    }
    public LauncherGame? GetGameInfo(string appName) => FindGameOrAddon(EaLauncherProvider.NativeId(appName)) is { } offer ? ToGame(offer) : null;
    public List<LauncherGame> GetDlcsForGame(string appName) => Find(EaLauncherProvider.NativeId(appName)) is { } game
        ? EaAddons.Of(game, _catalog).Where(addon => addon.CanInstall).Select(ToGame).ToList() : [];
    public string GetBaseGameAppName(string appName) =>
        new GameId(EaLauncherProvider.ProviderId, EaAddons.GameOf(EaLauncherProvider.NativeId(appName), _catalog, _installed)).ToString();
    public void InvalidateCache() => _catalog.Invalidate();
    public bool IsRunning(string appName)
    {
        var id = EaAddons.GameOf(EaLauncherProvider.NativeId(appName), _catalog, _installed);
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
            LogoImageUrl: offer.Metadata?.LogoImageUrl,
            LaunchNotice: LaunchNotice(offer),
            ServiceNotice: EaTitles.Find(offer.ContentId)?.Battlelog is { ServersFailJoins: true } ? UiStrings.EaMultiplayerUnreliable : null);
    }
    public Task<long?> GetGamePlaytimeSeconds(string appName, CancellationToken cancellationToken = default)
    {
        EaLauncherProvider.NativeId(appName);
        return Task.FromResult<long?>(null);
    }
    public async Task<StoreProductDetails?> GetStoreProductDetails(string appName, CancellationToken cancellationToken = default)
    {
        var generation = _auth.Generation;
        var offer = await _catalog.GetDetailsAsync(appName, cancellationToken);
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
    private static string? Description(EaOffer offer) => offer.Metadata?.Description ?? offer.Metadata?.ShortDescription;
    public Uri? GetStorePageUri(string appName) =>
        Find(EaLauncherProvider.NativeId(appName)) is { GameSlug.Length: > 0 } offer ? EaStore.ProductUri(offer.GameSlug) : null;

    // Saves are only synced around a launch, so games Crimson cannot start have none to show.
    public bool Supports(string appName) =>
        _cloudSaves is not null && Find(EaLauncherProvider.NativeId(appName)) is { } offer && CanStart(offer) &&
        _cloudSaves.Supports(offer, _installed.Find(offer.OfferId)?.InstallPath);
    public CloudSaveSyncStatus GetSyncStatus(string appName) => _cloudSaves?.GetSyncStatus(appName) ?? CloudSaveSyncStatus.Idle;

    public Task<bool> LaunchApp(string appName) => LaunchAsync(appName, null);

    /// <summary>Joins the server Battlelog picked. Succeeds only once the game itself is up.</summary>
    internal Task<bool> LaunchFromBattlelogAsync(string appName, string arguments) => LaunchAsync(appName, arguments);

    private async Task<bool> LaunchAsync(string appName, string? battlelogArguments)
    {
        var id = EaLauncherProvider.NativeId(appName);
        await _launchGate.WaitAsync();
        CancellationTokenSource? startup = null;
        try
        {
            LastLaunchError = null;
            if (_running is not null || _runtime.HasActiveSession) throw new EaLaunchException(UiStrings.EaCloseRunningClients);
            startup = new CancellationTokenSource(s_startupLimit);
            lock (_sync) { _startup = startup; _starting = id; }
            if (_hasOperation(appName)) throw new EaLaunchException(UiStrings.FinishOperationsBeforePlaying);
            var generation = _auth.Generation;
            var session = await _auth.RequireSessionAsync(startup.Token);
            var offer = await _catalog.RequireOfferAsync(appName, startup.Token);
            await _installed.LoadAsync(startup.Token);
            var installed = _installed.Find(id) ?? throw new EaLaunchException(UiStrings.RepairRequired);
            if (!CanStart(offer)) throw new EaLaunchException(UiStrings.EaLaunchNotSupported);
            EaLaunch.Resolve(offer, installed, battlelogArguments);
            if (_cloudSaves is not null)
            {
                // A conflict waits for the user, so only signing out ends the sync early.
                startup.CancelAfter(Timeout.InfiniteTimeSpan);
                await _cloudSaves.SyncBeforeLaunchAsync(session, offer, installed, startup.Token);
                startup.CancelAfter(s_startupLimit);
            }
            if (_auth.Generation != generation) throw new OperationCanceledException("The EA account changed.");
            var running = await _runtime.StartAsync(session, offer, installed, battlelogArguments, startup.Token);
            _running = running;
            lock (_sync) _playing = id;
            NotifyGame(id);
            Notify(() => RunningStateChanged?.Invoke(appName, true));
            _ = ObserveAsync(running, offer, installed, session.Identity.UserId);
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
    private async Task SyncAfterExitAsync(EaOffer offer, EaInstalledGame installed, string userId)
    {
        if (_cloudSaves is null) return;
        try
        {
            var session = await _auth.RequireSessionAsync();
            // The account may have changed while playing; never upload under another one.
            if (session.Identity.UserId == userId) await _cloudSaves.SyncAfterExitAsync(session, offer, installed);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.Warning("EA cloud save upload could not start ({ErrorType})", error.GetType().Name);
        }
    }
    private async Task ObserveAsync(IEaRunningGame running, EaOffer offer, EaInstalledGame installed, string userId)
    {
        var id = offer.OfferId;
        try { await running.Completion; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.Warning("EA game session failed ({ErrorType})", error.GetType().Name);
            var message = error is EaLaunchException ? error.Message : UiStrings.EaLaunchFailed;
            Notify(() => GameFailed?.Invoke(new GameId(EaLauncherProvider.ProviderId, id).ToString(), message));
        }
        finally
        {
            try { await running.DisposeAsync(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _log.Warning("EA game session cleanup failed ({ErrorType})", error.GetType().Name);
            }
            // The game stays marked as running until the upload ends, so it cannot start again in the middle of it.
            await SyncAfterExitAsync(offer, installed, userId);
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
        if (_auth.AuthenticationStatus == AuthenticationStatus.LoggedIn && FindGameOrAddon(id) is { } offer)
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
