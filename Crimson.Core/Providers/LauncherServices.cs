using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;
using Crimson.Core;
using Crimson.Models;
using Crimson.Resources;
using Serilog;

namespace Crimson.Providers;

/// <summary>Independent connections to store accounts; Crimson has no active launcher.</summary>
public sealed class LauncherAuthentication
{
    private readonly LauncherRegistry _registry;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger? _log;
    private readonly object _statusGate = new();
    private readonly Dictionary<string, AuthenticationStatus> _lastStatus = new(StringComparer.Ordinal);
    public IReadOnlyList<LauncherAccount> Accounts { get; }
    public event Action<string, AuthenticationStatus>? StatusChanged;
    public event Action<string>? SignInRequested;

    public LauncherAuthentication(LauncherRegistry registry, IUiDispatcher dispatcher, ILogger? log = null)
    {
        _registry = registry;
        _dispatcher = dispatcher;
        _log = log;
        Accounts = registry.Providers.Select(provider => new LauncherAccount(provider.Id, provider.DisplayName,
                provider.Authentication.AuthenticationStatus,
                connect: () => RequestSignIn(provider.Id),
                disconnect: () => _ = Logout(provider.Id)))
            .ToList().AsReadOnly();
        foreach (var provider in registry.Providers)
        {
            _lastStatus[provider.Id] = provider.Authentication.AuthenticationStatus;
            provider.Authentication.StatusChanged += status => Publish(provider.Id, status);
        }
    }

    /// <summary>Reads the account identity a provider publishes and mirrors it onto the shell account row.</summary>
    public async Task RefreshUser(string providerId)
    {
        LauncherUser? user = null;
        try
        {
            var provider = _registry.Get(providerId);
            user = provider.Authentication.AuthenticationStatus == AuthenticationStatus.LoggedIn
                ? await provider.Authentication.GetUser()
                : null;
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "Could not read the account identity for {ProviderId}", providerId);
            user = null;
        }
        _dispatcher.TryEnqueue(() => Accounts.Single(account => account.ProviderId == providerId).User = user);
    }

    private void Publish(string providerId, AuthenticationStatus status)
    {
        lock (_statusGate)
        {
            if (_lastStatus[providerId] == status) return;
            _lastStatus[providerId] = status;
        }
        _dispatcher.TryEnqueue(() => Accounts.Single(account => account.ProviderId == providerId).Status = status);
        if (status == AuthenticationStatus.LoggedIn) _ = RefreshUser(providerId);
        else _dispatcher.TryEnqueue(() => Accounts.Single(account => account.ProviderId == providerId).User = null);
        StatusChanged?.Invoke(providerId, status);
    }

    public async Task<AuthenticationStatus> CheckAuthStatus(string providerId)
    {
        var provider = _registry.Get(providerId);
        try
        {
            var status = await provider.Authentication.CheckAuthStatus();
            // A logout or account switch can win the provider gate after its check returns. Publish what the
            // provider says now, not the value the obsolete await produced.
            if (provider.Authentication.AuthenticationStatus != status)
                status = provider.Authentication.AuthenticationStatus;
            Publish(providerId, status);
            await RefreshUser(providerId);
            return status;
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "Could not check account for {ProviderId}", providerId);
            Publish(providerId, AuthenticationStatus.LoginFailed);
            return AuthenticationStatus.LoginFailed;
        }
    }

    public Task CheckAllAuthStatuses() => Task.WhenAll(_registry.Providers.Select(provider => CheckAuthStatus(provider.Id)));
    public Task Logout(string providerId) => _registry.Get(providerId).Authentication.Logout();
    public void RequestSignIn(string providerId)
    {
        if (_registry.Get(providerId).Authentication.AuthenticationStatus == AuthenticationStatus.LoggedIn) return;
        SignInRequested?.Invoke(providerId);
    }
}

/// <summary>One combined library. Account failures and logout affect only that provider's entries.</summary>
public sealed class LauncherLibrary : ILauncherLibrary
{
    private readonly LauncherRegistry _registry;
    private readonly ILogger? _log;
    private readonly LauncherInstaller? _installer;
    private readonly object _gate = new();
    private readonly Dictionary<string, List<LauncherGame>> _libraries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SemaphoreSlim> _refreshGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _knownGames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _launching = new(StringComparer.Ordinal);
    private int _accountGeneration;
    public event Action<IEnumerable<LauncherGame>>? LibraryUpdated;
    public event Action<LauncherGame>? GameStatusUpdated;
    public event Action<string, string>? GameFailed;

    /// <summary>A launch began or ended; a store reports its game as running only once it is up.</summary>
    public event Action<string>? LaunchingChanged;

    /// <summary>Games a store added since its previous published snapshot; a first load is not news.</summary>
    public event Action<IReadOnlyList<LauncherGame>>? GamesAdded;
    public IReadOnlyList<LauncherGame> CachedGames { get { lock (_gate) return Snapshot(); } }

    /// <summary>Changes whenever a store account connects or disconnects; presentation discards stale refreshes.</summary>
    public int AccountGeneration { get { lock (_gate) return _accountGeneration; } }

    /// <summary>A store is still checking its saved sign-in, or is signed in but has not delivered its first library.</summary>
    public bool IsLoading
    {
        get
        {
            lock (_gate)
                return _registry.Providers.Any(provider => provider.Authentication.AuthenticationStatus switch
                {
                    AuthenticationStatus.Checking => true,
                    AuthenticationStatus.LoggedIn => !_libraries.ContainsKey(provider.Id),
                    _ => false
                });
        }
    }

    public LauncherLibrary(LauncherRegistry registry, ILogger? log = null, LauncherInstaller? installer = null)
    {
        _registry = registry;
        _log = log;
        _installer = installer;
        foreach (var provider in registry.Providers)
        {
            _sessions[provider.Id] = 0;
            _refreshGates[provider.Id] = new(1, 1);
            provider.Library.LibraryUpdated += games => PublishProvider(provider, games);
            provider.Library.GameStatusUpdated += game =>
            {
                var valid = ValidateGame(provider, game);
                if (provider.Authentication.AuthenticationStatus != AuthenticationStatus.LoggedIn) return;
                lock (_gate)
                {
                    if (_libraries.TryGetValue(provider.Id, out var games))
                    {
                        var index = games.FindIndex(existing => existing.Id == valid.Id);
                        if (index >= 0) games[index] = valid;
                    }
                }
                GameStatusUpdated?.Invoke(valid);
            };
            provider.Library.GameFailed += (appName, message) =>
            {
                var id = GameId.Parse(appName);
                if (id.ProviderId == provider.Id) GameFailed?.Invoke(id.ToString(), message);
            };
            provider.Authentication.StatusChanged += status =>
            {
                if (status is not AuthenticationStatus.LoggedIn and not AuthenticationStatus.LoggedOut
                    and not AuthenticationStatus.LoginFailed) return;
                lock (_gate)
                {
                    _accountGeneration++;
                    _knownGames.Remove(provider.Id);
                    _libraries.Remove(provider.Id);
                    if (status is AuthenticationStatus.LoggedIn) return;
                    _sessions[provider.Id]++;
                }
                NotifyLibraryUpdated();
            };
        }
    }

    public async Task<IEnumerable<LauncherGame>> GetLibraryData(bool forceUpdate = false)
    {
        await Task.WhenAll(_registry.Providers.Select(provider =>
            Refresh(provider, library => library.GetLibraryData(forceUpdate))));
        lock (_gate) return Snapshot();
    }

    /// <summary>Refreshes one provider; a shortcut must not wait for another store's network calls.</summary>
    public async Task<IEnumerable<LauncherGame>> GetLibraryDataFor(string providerId)
    {
        var provider = _registry.Get(providerId);
        await Refresh(provider, library => library.GetLibraryData());
        lock (_gate) return Snapshot();
    }

    /// <summary>The load behind an interactive sign-in: no game of this store is still on its way when it ends.</summary>
    public Task LoadSignedInLibrary(string providerId) =>
        Refresh(_registry.Get(providerId), library => library.GetSettledLibraryData());

    private async Task Refresh(ILauncherProvider provider,
        Func<ILauncherLibrary, Task<IEnumerable<LauncherGame>>> load)
    {
        await _refreshGates[provider.Id].WaitAsync();
        int session;
        lock (_gate) session = _sessions[provider.Id];
        try
        {
            if (provider.Authentication.AuthenticationStatus != AuthenticationStatus.LoggedIn) return;
            var games = ValidateGames(provider, await load(provider.Library));
            PublishGames(provider, games, expectedSession: session);
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, "Could not refresh library for {ProviderId}", provider.Id);
            if (SettleFailedLoad(provider, session)) NotifyLibraryUpdated();
        }
        finally { _refreshGates[provider.Id].Release(); }
    }

    /// <summary>A failed first load still settles, so the page stops waiting for this store.</summary>
    private bool SettleFailedLoad(ILauncherProvider provider, int session)
    {
        lock (_gate)
            return session == _sessions[provider.Id] &&
                provider.Authentication.AuthenticationStatus == AuthenticationStatus.LoggedIn &&
                _libraries.TryAdd(provider.Id, []);
    }

    private void PublishProvider(ILauncherProvider provider, IEnumerable<LauncherGame> games)
    {
        var valid = ValidateGames(provider, games);
        PublishGames(provider, valid, expectedSession: null);
    }

    private void PublishGames(ILauncherProvider provider, List<LauncherGame> games, int? expectedSession)
    {
        List<LauncherGame> added;
        lock (_gate)
        {
            if (provider.Authentication.AuthenticationStatus != AuthenticationStatus.LoggedIn) return;
            if (expectedSession is { } session && session != _sessions[provider.Id]) return;
            added = _knownGames.TryGetValue(provider.Id, out var previous)
                ? games.Where(game => !previous.Contains(game.AppName)).ToList()
                : [];
            _knownGames[provider.Id] = games.Select(game => game.AppName).ToHashSet(StringComparer.Ordinal);
            _libraries[provider.Id] = games;
        }
        if (added.Count > 0) GamesAdded?.Invoke(added);
        NotifyLibraryUpdated();
    }

    private void NotifyLibraryUpdated()
    {
        List<LauncherGame> snapshot;
        lock (_gate) snapshot = Snapshot();
        LibraryUpdated?.Invoke(snapshot);
    }

    // Called under _gate; sort/filter belongs to presentation, never to a selected store.
    private List<LauncherGame> Snapshot() => _registry.Providers
        .Where(provider => provider.Authentication.AuthenticationStatus == AuthenticationStatus.LoggedIn)
        .SelectMany(provider => _libraries.GetValueOrDefault(provider.Id) ?? []).ToList();

    public LauncherGame? GetGameInfo(string appName)
    {
        var provider = Resolve(appName);
        var game = provider.Library.GetGameInfo(GameId.Parse(appName).ToString());
        return game is null ? null : ValidateGame(provider, game);
    }

    public List<LauncherGame> GetDlcsForGame(string appName)
    {
        var provider = Resolve(appName);
        return ValidateGames(provider, provider.Library.GetDlcsForGame(GameId.Parse(appName).ToString()));
    }

    /// <summary>A job started for an owned addon still belongs to its base game's page.</summary>
    public bool IsOperationForGame(string operationAppName, string gameAppName) =>
        string.Equals(GetBaseGameAppName(operationAppName), GetBaseGameAppName(gameAppName), StringComparison.Ordinal);

    public string GetBaseGameAppName(string appName)
    {
        var provider = Resolve(appName);
        return provider.Library.GetBaseGameAppName(GameId.Parse(appName).ToString());
    }

    public async Task<bool> LaunchApp(string appName)
    {
        var id = GameId.Parse(appName);
        var provider = _registry.Get(id.ProviderId);
        if (provider.Authentication.AuthenticationStatus != AuthenticationStatus.LoggedIn ||
            provider.Library.GetGameInfo(id.ToString()) is not { CanLaunch: true }) return false;
        if (_installer?.HoldsOperationFor(id.ToString()) == true)
        {
            LastLaunchError = UiStrings.FinishOperationsBeforePlaying;
            return false;
        }
        bool first;
        lock (_gate) first = _launching.Add(id.ToString());
        if (first) LaunchingChanged?.Invoke(id.ToString());
        try
        {
            // Licenses, IPC, helper processes and their lifetimes remain provider-owned.
            var launched = await provider.Library.LaunchApp(id.ToString());
            LastLaunchError = launched ? null : provider.Library.LastLaunchError;
            return launched;
        }
        finally
        {
            if (first)
            {
                lock (_gate) _launching.Remove(id.ToString());
                LaunchingChanged?.Invoke(id.ToString());
            }
        }
    }

    public bool IsLaunching(string appName) { lock (_gate) return _launching.Contains(appName); }

    public void InvalidateCache()
    {
        foreach (var provider in _registry.Providers) provider.Library.InvalidateCache();
    }

    public string? LastLaunchError { get; private set; }
    private ILauncherProvider Resolve(string appName) => _registry.Get(GameId.Parse(appName).ProviderId);
    private static List<LauncherGame> ValidateGames(ILauncherProvider provider, IEnumerable<LauncherGame> games) =>
        games.Select(game => ValidateGame(provider, game)).ToList();
    private static LauncherGame ValidateGame(ILauncherProvider provider, LauncherGame game) =>
        game.Id.ProviderId == provider.Id ? game : throw new InvalidOperationException("Provider returned a foreign game identity.");
}

/// <summary>Routes qualified jobs to their owner independently of account connection and UI navigation.</summary>
public sealed class LauncherInstaller : ILauncherInstaller
{
    private readonly LauncherRegistry _registry;
    private readonly object _pendingGate = new();
    private readonly List<InstallItem> _pending = [];
    private int _dispatchScheduled;
    public event Action<InstallItem>? InstallationStatusChanged;
    public event Action<InstallItem>? InstallProgressUpdate;
    public event Action<OperationSnapshot>? OperationUpdated;
    public event Action<OperationSnapshot>? TransferRatesUpdated;
    public event Action<OperationSnapshot>? OperationError;
    private ILauncherInstaller? CurrentInstaller => _registry.Providers
        .Select(provider => provider.Installer).FirstOrDefault(installer => installer?.CurrentInstall is
            { Status: not ActionStatus.Success and not ActionStatus.Failed and not ActionStatus.Cancelled });
    public InstallItem? CurrentInstall => CurrentInstaller?.CurrentInstall;
    public OperationSnapshot? CurrentOperation => _registry.Providers
        .Select(provider => provider.Installer?.CurrentOperation).FirstOrDefault(operation => operation?.IsActive == true);
    public bool SupportsPause => _registry.Providers.Any(provider => provider.Installer?.SupportsPause == true);
    public bool SupportsShortcuts => _registry.Providers.Any(provider => provider.Installer?.SupportsShortcuts == true);

    public LauncherInstaller(LauncherRegistry registry)
    {
        _registry = registry;
        foreach (var provider in registry.Providers)
        {
            if (provider.Installer is not { } installer) continue;
            installer.InstallationStatusChanged += item =>
            {
                RequireOwner(provider, item);
                InstallationStatusChanged?.Invoke(item);
                if (item.Status is ActionStatus.Success or ActionStatus.Failed or ActionStatus.Cancelled)
                    ScheduleDispatch();
            };
            installer.InstallProgressUpdate += item =>
            {
                RequireOwner(provider, item);
                InstallProgressUpdate?.Invoke(item);
            };
            installer.OperationUpdated += operation =>
            {
                RequireOperationOwner(provider, operation);
                OperationUpdated?.Invoke(operation);
                if (!operation.IsActive) ScheduleDispatch();
            };
            installer.TransferRatesUpdated += operation =>
            {
                RequireOperationOwner(provider, operation);
                TransferRatesUpdated?.Invoke(operation);
            };
            installer.OperationError += operation =>
            {
                RequireOperationOwner(provider, operation);
                OperationError?.Invoke(operation);
            };
        }
    }

    public IReadOnlyList<OperationSnapshot> GetQueueOperations()
    {
        var queued = _registry.Providers.SelectMany(provider => provider.Installer?.GetQueueOperations() ?? []).ToList();
        lock (_pendingGate) return queued.Concat(_pending.Select(OperationSnapshot.From)).ToList();
    }
    public IReadOnlyList<OperationSnapshot> GetHistoryOperations() => _registry.Providers
        .SelectMany(provider => provider.Installer?.GetHistoryOperations() ?? []).ToList();
    public bool RetryFailedOperation(string appName)
    {
        var id = GameId.Parse(appName);
        var installer = _registry.Get(id.ProviderId).Installer;
        if (installer is null) return false;
        lock (_pendingGate)
        {
            if (_pending.Count > 0 || HasOtherActiveProvider(id.ProviderId)) return false;
        }
        return installer.RetryFailedOperation(id.ToString());
    }

    public OperationSnapshot? GetActiveOperationForGame(string appName)
    {
        var id = GameId.Parse(appName);
        var normalized = id.ToString();
        if (OptionalInstaller(normalized)?.GetActiveOperationForGame(normalized) is { } active)
            return active;

        List<InstallItem> candidates;
        lock (_pendingGate)
            candidates = _pending.Where(item => GameId.Parse(item.AppName).ProviderId == id.ProviderId).ToList();
        if (candidates.Count == 0) return null;

        var library = _registry.Get(id.ProviderId).Library;
        var baseGame = library.GetBaseGameAppName(normalized);
        var match = candidates.FirstOrDefault(item =>
            string.Equals(item.AppName, normalized, StringComparison.Ordinal) ||
            string.Equals(library.GetBaseGameAppName(item.AppName), baseGame, StringComparison.Ordinal));
        return match is null ? null : OperationSnapshot.From(match);
    }

    public bool TryAddToQueue(InstallItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var id = GameId.Parse(item.AppName);
        var installer = _registry.Get(id.ProviderId).Installer;
        if (installer is null || !installer.Supports(item.Action)) return false;
        // Keep the exact shell object when it is already qualified: providers map later notices by reference.
        var normalized = string.Equals(item.AppName, id.ToString(), StringComparison.Ordinal)
            ? item : item.ForGame(id.ToString());
        if (IsRunningOrQueued(installer, normalized)) return false;
        var held = false;
        lock (_pendingGate)
        {
            // One provider job at a time: the shared downloads UI can display only one active operation.
            if (_pending.Count > 0 || HasOtherActiveProvider(id.ProviderId))
            {
                if (ContainsPending(normalized.AppName)) return false;
                _pending.Add(normalized);
                held = true;
            }
        }
        if (held)
        {
            OperationUpdated?.Invoke(OperationSnapshot.From(normalized));
            return true;
        }
        return installer.TryAddToQueue(normalized);
    }

    private static bool IsRunningOrQueued(ILauncherInstaller installer, InstallItem item)
    {
        if (installer.CurrentInstall is { } running &&
            string.Equals(running.AppName, item.AppName, StringComparison.Ordinal) &&
            running.Status is not (ActionStatus.Success or ActionStatus.Failed or ActionStatus.Cancelled))
            return true;
        return installer.GetQueueOperations().Any(queued =>
            string.Equals(queued.AppName, item.AppName, StringComparison.Ordinal) && queued.IsActive);
    }

    private bool ContainsPending(string appName) =>
        _pending.Any(item => string.Equals(item.AppName, appName, StringComparison.Ordinal));

    /// <summary>
    /// Jobs held here behind another store's job have not reached their provider, so the provider's own launch guard
    /// cannot see them.
    /// </summary>
    public bool HoldsOperationFor(string appName)
    {
        var id = GameId.Parse(appName);
        List<string> held;
        lock (_pendingGate)
            held = _pending.Select(item => item.AppName)
                .Where(name => GameId.Parse(name).ProviderId == id.ProviderId).ToList();
        if (held.Count == 0) return false;
        var library = _registry.Get(id.ProviderId).Library;
        var baseGame = library.GetBaseGameAppName(id.ToString());
        return held.Any(name => string.Equals(library.GetBaseGameAppName(name), baseGame, StringComparison.Ordinal));
    }
    public void ReportPreparationFailure(string appName, ActionType action, OperationFailure failure)
    {
        if (string.IsNullOrWhiteSpace(appName)) return;
        OptionalInstaller(appName)?.ReportPreparationFailure(GameId.Parse(appName).ToString(), action, failure);
    }
    public void ReportPreparationFailure(string appName, ActionType action, Exception exception)
    {
        if (string.IsNullOrWhiteSpace(appName)) return;
        OptionalInstaller(appName)?.ReportPreparationFailure(GameId.Parse(appName).ToString(), action, exception);
    }
    public void ReportSecondaryFailure(InstallItem install, OperationFailure failure) =>
        OptionalInstaller(install.AppName)?.ReportSecondaryFailure(install, failure);
    private ILauncherInstaller? OptionalInstaller(string appName) =>
        _registry.Get(GameId.Parse(appName).ProviderId).Installer;

    public bool Supports(ActionType action) => _registry.Providers.Any(provider => provider.Installer?.Supports(action) == true);
    public bool Supports(string appName, ActionType action) =>
        _registry.Get(GameId.Parse(appName).ProviderId).Installer?.Supports(action) == true;
    public bool SupportsShortcutsFor(string appName) =>
        _registry.Get(GameId.Parse(appName).ProviderId).Installer?.SupportsShortcuts == true;

    public void AddToQueue(InstallItem item)
    {
        var id = GameId.Parse(item.AppName);
        var installer = _registry.Get(id.ProviderId).Installer;
        if (installer is null || !installer.Supports(item.Action))
            throw new NotSupportedException($"This launcher does not support {item.Action}.");
        TryAddToQueue(item);
    }

    private bool HasOtherActiveProvider(string providerId) => _registry.Providers.Any(provider =>
        provider.Id != providerId && IsActive(provider));

    private bool HasAnyActiveProvider() => _registry.Providers.Any(IsActive);

    private static bool IsActive(ILauncherProvider provider) =>
        provider.Installer?.CurrentOperation is { IsActive: true } ||
        provider.Installer?.CurrentInstall is { Status: not (ActionStatus.Success or ActionStatus.Failed or ActionStatus.Cancelled) };

    /// <summary>Starts shell-pending jobs one at a time once no provider is busy.</summary>
    private void ScheduleDispatch()
    {
        if (Interlocked.Exchange(ref _dispatchScheduled, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                for (var attempt = 0; attempt < 40; attempt++)
                {
                    if (DispatchPending()) return;
                    await Task.Delay(250);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _dispatchScheduled, 0);
                if (HasPendingReadyToDispatch()) ScheduleDispatch();
            }
        });
    }

    private bool HasPendingReadyToDispatch()
    {
        lock (_pendingGate) return _pending.Count > 0 && !HasAnyActiveProvider();
    }

    private bool DispatchPending()
    {
        while (true)
        {
            InstallItem next;
            ILauncherInstaller installer;
            lock (_pendingGate)
            {
                if (_pending.Count == 0) return true;
                if (HasAnyActiveProvider()) return false;
                next = _pending[0];
                _pending.RemoveAt(0);
                installer = OptionalInstaller(next.AppName)!;
            }
            if (installer.TryAddToQueue(next)) return true;
        }
    }

    public List<string> GetQueueItemNames()
    {
        var queued = _registry.Providers.SelectMany(provider => provider.Installer?.GetQueueItemNames() ?? []).ToList();
        lock (_pendingGate) return queued.Concat(_pending.Select(item => item.AppName)).ToList();
    }
    public List<string> GetHistoryItemsNames() => _registry.Providers
        .SelectMany(provider => provider.Installer?.GetHistoryItemsNames() ?? []).ToList();
    public void CancelInstall(string appName)
    {
        var id = GameId.Parse(appName).ToString();
        InstallItem? pending = null;
        lock (_pendingGate)
        {
            pending = _pending.FirstOrDefault(item => string.Equals(item.AppName, id, StringComparison.Ordinal));
            if (pending is not null)
            {
                _pending.Remove(pending);
                pending.Status = ActionStatus.Cancelled;
                pending.Phase = OperationPhase.Queued;
            }
        }
        if (pending is not null)
        {
            OperationUpdated?.Invoke(OperationSnapshot.From(pending));
            return;
        }
        Resolve(appName).CancelInstall(id);
    }
    public void PauseInstall() { if (SupportsPause) CurrentInstaller?.PauseInstall(); }
    public void ResumeInstall() { if (SupportsPause) CurrentInstaller?.ResumeInstall(); }
    public void PauseInstall(string appName)
    {
        var installer = Resolve(appName);
        if (installer.SupportsPause && installer.CurrentInstall?.AppName == appName) installer.PauseInstall();
    }
    public void ResumeInstall(string appName)
    {
        var installer = Resolve(appName);
        if (installer.SupportsPause && installer.CurrentInstall?.AppName == appName) installer.ResumeInstall();
    }
    public Task StopProcessing() => CurrentInstaller?.StopProcessing() ?? Task.CompletedTask;
    public Task LoadPendingInstalls() => Task.WhenAll(_registry.Providers
        .Where(provider => provider.Authentication.AuthenticationStatus == AuthenticationStatus.LoggedIn)
        .Select(provider => provider.Installer?.LoadPendingInstalls() ?? Task.CompletedTask));
    public Task<(double DownloadBytes, double InstallBytes)> GetGameDownloadInstallSizes(
        string appName, CancellationToken cancellationToken = default) =>
        Resolve(appName).GetGameDownloadInstallSizes(appName, cancellationToken);
    public Task<long?> GetInstalledSizeBytes(string appName, CancellationToken cancellationToken = default) =>
        OptionalInstaller(appName)?.GetInstalledSizeBytes(GameId.Parse(appName).ToString(), cancellationToken)
        ?? Task.FromResult<long?>(null);
    public Task<InstallLanguageChoice?> GetInstallLanguages(string appName, CancellationToken cancellationToken = default) =>
        OptionalInstaller(appName) is IInstallLanguageSource source
            ? source.GetInstallLanguages(GameId.Parse(appName).ToString(), cancellationToken)
            : Task.FromResult<InstallLanguageChoice?>(null);
    public Task<(double DownloadBytes, double InstallBytes)> GetSizesForLanguages(
        string appName, IReadOnlyList<string> languages, CancellationToken cancellationToken = default) =>
        Resolve(appName) is IInstallLanguageSource source
            ? source.GetSizesForLanguages(GameId.Parse(appName).ToString(), languages, cancellationToken)
            : throw new NotSupportedException("This launcher does not offer install languages.");
    public bool SupportsAddons(string appName) => OptionalInstaller(appName) is IInstallAddonSource;
    public IReadOnlyList<LauncherGame> GetAddons(string appName) =>
        OptionalInstaller(appName) is IInstallAddonSource source ? source.GetAddons(GameId.Parse(appName).ToString()) : [];
    public Task<long?> GetAddonSizeBytes(string appName, CancellationToken cancellationToken = default) =>
        OptionalInstaller(appName) is IInstallAddonSource source
            ? source.GetAddonSizeBytes(GameId.Parse(appName).ToString(), cancellationToken)
            : Task.FromResult<long?>(null);
    public bool SupportsImport(string providerId) => _registry.Get(providerId).Installer?.Supports(ActionType.Import) == true;
    public async Task<IReadOnlyList<ImportCandidate>> DiscoverImportCandidates(
        string? providerId = null, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ILauncherProvider> providers = providerId is null ? _registry.Providers.ToList() : [_registry.Get(providerId)];
        var found = await Task.WhenAll(providers.Select(provider => DiscoverImportCandidates(provider, cancellationToken)));
        return found.SelectMany(candidates => candidates).ToList();
    }
    private static async Task<IReadOnlyList<ImportCandidate>> DiscoverImportCandidates(
        ILauncherProvider provider, CancellationToken cancellationToken)
    {
        if (provider.Installer is not IInstallImportSource source) return [];
        return (await source.DiscoverImportCandidates(cancellationToken)).Select(candidate =>
        {
            var id = GameId.Parse(candidate.AppName);
            if (id.ProviderId != provider.Id)
                throw new InvalidOperationException("Provider emitted a foreign import identity.");
            return candidate with { AppName = id.ToString() };
        }).ToList();
    }
    /// <summary>Null when the folder is acceptable, or when the provider does not validate imports.</summary>
    public Task<OperationFailure?> ValidateImportLocation(string appName, string installPath, CancellationToken cancellationToken = default) =>
        OptionalInstaller(appName) is IInstallImportSource source
            ? source.ValidateImportLocation(GameId.Parse(appName).ToString(), installPath, cancellationToken)
            : Task.FromResult<OperationFailure?>(null);
    private ILauncherInstaller Resolve(string appName) =>
        _registry.Get(GameId.Parse(appName).ProviderId).Installer
        ?? throw new NotSupportedException("This launcher does not provide installation support.");
    private static void RequireOperationOwner(ILauncherProvider provider, OperationSnapshot operation)
    {
        if (string.IsNullOrWhiteSpace(operation.AppName)) return;
        if (GameId.Parse(operation.AppName).ProviderId != provider.Id)
            throw new InvalidOperationException("Provider emitted a foreign operation identity.");
    }
    private static void RequireOwner(ILauncherProvider provider, InstallItem item)
    {
        if (string.IsNullOrWhiteSpace(item.AppName)) return;
        if (GameId.Parse(item.AppName).ProviderId != provider.Id)
            throw new InvalidOperationException("Provider emitted a foreign installation identity.");
    }
}
