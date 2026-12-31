using Crimson.Resources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crimson.Core;
using Crimson.Interfaces;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Utils;
using Microsoft.Extensions.Logging;

namespace Crimson.ViewModels;

/// <summary>
/// Page for Showing Details of individual game and allowing play
/// download and other options
/// </summary>
public partial class GameInfoViewModel : ObservableObject, INavigationAware
{
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IArtworkCache? _artworkCache;
    private readonly LauncherRegistry _launchers;
    private IGameDetailsSource? _details;
    private IGameCloudSaves? _cloudSaves;
    private Uri? _storePageUri;
    private int _navigationGeneration;
    private readonly LauncherInstaller _installer;
    private readonly LauncherLibrary _libraryManager;
    private readonly ILogger<GameInfoViewModel> _log;
    private CloudSaveSyncStatus _cloudSyncStatus;
    private bool _isGameRunning;
    private CancellationTokenSource? _storeDetailsCancellation;
    private int _noticeGeneration;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    private string _actionErrorMessage = string.Empty;

    public bool HasActionError => !string.IsNullOrWhiteSpace(ActionErrorMessage);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StorePageUri), nameof(CanViewStore))]
    private LauncherGame? _game;

    // Store links are provider-owned: Epic publishes a product page, other stores may publish none.
    public Uri? StorePageUri => _storePageUri;
    public bool CanViewStore => _storePageUri is not null;

    partial void OnGameChanged(LauncherGame? value)
    {
        var library = value is null ? null : _launchers.Get(value.Id.ProviderId).Library;
        _details = library as IGameDetailsSource;
        _cloudSaves = library as IGameCloudSaves;
        _storePageUri = value is null ? null : _details?.GetStorePageUri(value.AppName);
        OnPropertyChanged(nameof(StorePageUri));
        OnPropertyChanged(nameof(CanViewStore));
    }

    [ObservableProperty]
    private bool _isInstalled;

    [ObservableProperty]
    private bool _isManageEnabled;

    [ObservableProperty]
    private bool _isImportVisible;

    [ObservableProperty]
    private bool _isImportEnabled;

    [ObservableProperty]
    private string _primaryActionButtonText;

    [ObservableProperty]
    private GamePrimaryAction _primaryAction;

    [ObservableProperty]
    private bool _isPrimaryActionEnabled = true;

    [ObservableProperty]
    private bool _isProgressRingVisible;

    [ObservableProperty]
    private bool _isProgressRingIndeterminate;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private string? _coverImageUrl;

    [ObservableProperty]
    private string? _coverLogoUrl;

    [ObservableProperty]
    private bool _hasCoverImage;

    [ObservableProperty]
    private string? _heroImageUrl;

    [ObservableProperty]
    private bool _hasHeroImage;

    [ObservableProperty]
    private IReadOnlyList<StoreProductImage> _screenshots = [];

    [ObservableProperty]
    private bool _hasScreenshots;

    [ObservableProperty]
    private string _developerName = string.Empty;

    [ObservableProperty]
    private string _publisherName = string.Empty;

    [ObservableProperty]
    private string _gameDescription = string.Empty;

    [ObservableProperty]
    private string _launchNotice = string.Empty;

    [ObservableProperty]
    private bool _hasLaunchNotice;

    [ObservableProperty]
    private string _serviceNotice = string.Empty;

    [ObservableProperty]
    private bool _hasServiceNotice;

    [ObservableProperty]
    private bool _hasGameDescription;

    [ObservableProperty]
    private bool _isDetailsLoading;

    [ObservableProperty]
    private bool _isStoreDetailsUnavailable;

    [ObservableProperty]
    private string _tagsText = string.Empty;

    [ObservableProperty]
    private bool _hasTags;

    [ObservableProperty]
    private string _releaseDateText = UiStrings.Unavailable;

    [ObservableProperty]
    private string _lastUpdatedText = UiStrings.Unavailable;

    [ObservableProperty]
    private string _totalPlayTimeText = UiStrings.Unavailable;

    [ObservableProperty]
    private IReadOnlyList<StoreSystemRequirement> _windowsRequirements = [];

    [ObservableProperty]
    private bool _hasWindowsRequirements;

    [ObservableProperty]
    private string _gameStatusText = string.Empty;

    [ObservableProperty]
    private string _installedVersion = UiStrings.Unavailable;

    // Event for showing install dialog
    public event Func<Task> ShowInstallDialogRequested;

    // Event for requesting folder picker from view
    public event Func<Task<string>> FolderPickerRequested;

    public GameInfoViewModel(ILogger<GameInfoViewModel> logger,
            LauncherInstaller installer,
            LauncherLibrary libraryManager,
            LauncherRegistry launchers,
            IUiDispatcher uiDispatcher,
            IArtworkCache? artworkCache = null)
    {
        _uiDispatcher = uiDispatcher;
        _artworkCache = artworkCache;
        _launchers = launchers;
        _log = logger;
        _installer = installer;
        _libraryManager = libraryManager;
    }

    public async Task OnNavigatedTo(object parameter)
    {
        OnNavigatedFrom();
        if (parameter is not string requested) return;
        var appName = GameId.Parse(requested).ToString();

        var generation = Volatile.Read(ref _navigationGeneration);
        var accountGeneration = _libraryManager.AccountGeneration;
        Game = _libraryManager.GetGameInfo(appName);
        if (Game is null) return;

        // Rich per-game data is an optional provider capability; the page hides what is absent.
        ActionErrorMessage = string.Empty;
        ApplyCatalogMetadata(Game);
        _ = CacheGameArtworkAsync(Game, generation, accountGeneration);
        _installer.OperationError += HandleActionNotice;
        _libraryManager.GameStatusUpdated += CheckGameStatus;
        _libraryManager.LaunchingChanged += HandleLaunchingChanged;
        _installer.OperationUpdated += HandleOperationUpdated;
        if (_cloudSaves is not null)
        {
            _cloudSaves.SyncStatusChanged += HandleCloudSyncStatusChanged;
            _cloudSyncStatus = _cloudSaves.GetSyncStatus(appName);
        }
        if (_details is not null)
        {
            _details.RunningStateChanged += HandleGameRunningStateChanged;
            _isGameRunning = _details.IsRunning(appName);
        }
        CheckGameStatus(Game);

        _storeDetailsCancellation = new CancellationTokenSource();
        await Task.WhenAll(
            LoadStoreDetails(appName, _storeDetailsCancellation.Token),
            LoadPlaytime(appName, _storeDetailsCancellation.Token));
    }

    private async Task CacheGameArtworkAsync(LauncherGame game, int generation, int accountGeneration)
    {
        if (_artworkCache is null) return;
        var coverUrl = CoverImageUrl;
        var heroUrl = HeroImageUrl;
        var logoUrl = CoverLogoUrl;

        try
        {
            var images = await Task.WhenAll(
                _artworkCache.GetImageUriAsync(coverUrl),
                _artworkCache.GetImageUriAsync(heroUrl),
                _artworkCache.GetImageUriAsync(logoUrl));
            _uiDispatcher.TryEnqueue(() =>
            {
                if (generation != Volatile.Read(ref _navigationGeneration) ||
                    accountGeneration != _libraryManager.AccountGeneration || !ReferenceEquals(Game, game)) return;
                CoverImageUrl = images[0];
                HeroImageUrl = images[1];
                CoverLogoUrl = images[2];
            });
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to load game artwork");
        }
    }

    private void HandleActionNotice(OperationSnapshot operation)
    {
        if (operation.ShowErrorDialog || operation.Failure is not { } failure) return;
        var game = Game;
        if (game is null || !_libraryManager.IsOperationForGame(operation.AppName, game.AppName)) return;
        var generation = _noticeGeneration;
        _uiDispatcher.TryEnqueue(() =>
        {
            if (generation != _noticeGeneration || !ReferenceEquals(Game, game)) return;
            ActionErrorMessage = UiStrings.Format(UiStrings.MessageSuggestionFormat, failure.Message, failure.SuggestedAction);
        });
    }

    private void UnregisterEventHandlers()
    {
        _noticeGeneration++;
        _installer.OperationError -= HandleActionNotice;
        _libraryManager.GameStatusUpdated -= CheckGameStatus;
        _libraryManager.LaunchingChanged -= HandleLaunchingChanged;
        _installer.OperationUpdated -= HandleOperationUpdated;
        if (_cloudSaves is not null)
            _cloudSaves.SyncStatusChanged -= HandleCloudSyncStatusChanged;
        if (_details is not null)
            _details.RunningStateChanged -= HandleGameRunningStateChanged;
    }

    private void HandleCloudSyncStatusChanged(string appName, CloudSaveSyncStatus status)
    {
        if (Game is null || appName != Game.AppName) return;
        _uiDispatcher.TryEnqueue(() =>
        {
            if (Game?.AppName != appName) return;
            _cloudSyncStatus = status;
            RefreshActionState();
        });
    }

    private void HandleGameRunningStateChanged(string appName, bool isRunning)
    {
        if (Game is null || appName != Game.AppName) return;
        _uiDispatcher.TryEnqueue(() =>
        {
            if (Game?.AppName != appName) return;
            _isGameRunning = isRunning;
            RefreshActionState();
        });
    }

    private void HandleLaunchingChanged(string appName) =>
        _uiDispatcher.TryEnqueue(() =>
        {
            if (Game?.AppName == appName) RefreshActionState();
        });

    private void CancelStoreDetailsRequest()
    {
        _storeDetailsCancellation?.Cancel();
        _storeDetailsCancellation?.Dispose();
        _storeDetailsCancellation = null;
    }

    public event Action<string>? LaunchFailed;

    [RelayCommand]
    private async Task PrimaryActionAsync()
    {
        var requestedAction = GetPrimaryOperationAction();
        try
        {
            if (!CanRunPrimaryAction()) return;
            ActionErrorMessage = string.Empty;
            _log.LogInformation("GameInfoPage: Primary Action Button Clicked for {Game}", Game.AppTitle);

            if (Game.LocalAppState?.InstallStatus == InstallState.Installed)
            {
                await LaunchGameAsync(Game);
                return;
            }

            if (Game.LocalAppState?.InstallStatus == InstallState.NeedUpdate)
            {
                _log.LogInformation("GameInfoPage: Updating Game {Game}", Game.AppTitle);
                _installer.AddToQueue(new InstallItem(Game.AppName, ActionType.Update, Game.LocalAppState.InstallPath));
                return;
            }

            if (Game.LocalAppState?.InstallStatus == InstallState.Broken)
            {
                _log.LogInformation("GameInfoPage: Repairing Game {Game}", Game.AppTitle);
                _installer.AddToQueue(new InstallItem(Game.AppName, ActionType.Repair, Game.LocalAppState.InstallPath));
                return;
            }

            if (ShowInstallDialogRequested != null)
            {
                await ShowInstallDialogRequested.Invoke();
            }
            else
            {
                _installer.ReportPreparationFailure(Game.AppName, ActionType.Install, new OperationFailure(
                    OperationFailureKind.Unknown, "install_dialog_unavailable", UiStrings.TheInstallationDialogCouldNotBeOpened,
                    UiStrings.RestartCrimsonAndTryAgain, false));
            }
        }
        catch (Exception ex)
        {
            _log.LogError("PrimaryActionAsync failed: {ErrorType}", ex.GetType().Name);
            ReportPrimaryActionFailure(requestedAction, ex);
            RefreshActionState();
        }
    }

    private async Task LaunchGameAsync(LauncherGame game)
    {
        _log.LogInformation("GameInfoPage: Starting Game {Game}", game.AppTitle);
        if (await _libraryManager.LaunchApp(game.AppName)) return;
        var reason = _libraryManager.LastLaunchError;
        if (!string.IsNullOrWhiteSpace(reason)) LaunchFailed?.Invoke(reason);
    }

    private void ReportPrimaryActionFailure(ActionType action, Exception exception) =>
        _installer.ReportPreparationFailure(Game?.AppName ?? string.Empty, action, exception);

    private ActionType GetPrimaryOperationAction() => PrimaryAction switch
    {
        GamePrimaryAction.Update => ActionType.Update,
        GamePrimaryAction.Repair => ActionType.Repair,
        _ => ActionType.Install
    };

    private void RefreshActionState()
    {
        if (Game is null) return;
        ApplyGameStatus(Game.LocalAppState?.InstallStatus);
        ApplyOperation(FindOperation(Game.AppName));
        ApplyCloudSyncStatus();
        ApplyRunningState();
    }

    /// <summary>
    /// While the game starts or runs the primary action is locked behind a "Playing" status, so
    /// a second launch cannot race the first one or the exit-triggered save upload.
    /// Games that allow multiple instances keep an enabled Play button.
    /// </summary>
    private void ApplyRunningState()
    {
        if (Game is null || !_isGameRunning && !_libraryManager.IsLaunching(Game.AppName) ||
            _details?.AllowsMultipleInstances(Game.AppName) == true) return;
        // A post-exit sync keeps the game marked as running; the sync label wins.
        if (_cloudSyncStatus != CloudSaveSyncStatus.Idle) return;

        PrimaryAction = GamePrimaryAction.None;
        PrimaryActionButtonText = UiStrings.Playing;
        IsPrimaryActionEnabled = false;
        IsManageEnabled = false;
        IsImportEnabled = false;
        GameStatusText = UiStrings.Playing;
    }

    /// <summary>
    /// While a cloud save sync runs for this game the primary action shows the sync
    /// status and is disabled. The launch path also waits for an in-flight sync, and the
    /// game stays marked running until a post-exit sync finishes.
    /// </summary>
    private void ApplyCloudSyncStatus()
    {
        var label = _cloudSyncStatus switch
        {
            CloudSaveSyncStatus.Checking => UiStrings.CheckingCloudSaves,
            CloudSaveSyncStatus.Downloading => UiStrings.DownloadingCloudSaves,
            CloudSaveSyncStatus.Uploading => UiStrings.UploadingCloudSaves,
            _ => null
        };
        if (label is null) return;

        PrimaryAction = GamePrimaryAction.None;
        PrimaryActionButtonText = label;
        IsPrimaryActionEnabled = false;
        IsManageEnabled = false;
        IsProgressRingVisible = true;
        IsProgressRingIndeterminate = true;
    }

    private void HandleOperationUpdated(OperationSnapshot operation)
    {
        try
        {
            if (Game is null || !_libraryManager.IsOperationForGame(operation.AppName, Game.AppName))
                return;
            var appName = Game.AppName;
            _uiDispatcher.TryEnqueue(() =>
            {
                if (Game?.AppName != appName) return;
                ApplyOperation(FindOperation(appName));
                ApplyCloudSyncStatus();
                ApplyRunningState();
            });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "HandleOperationUpdated failed");
        }
    }

    private OperationSnapshot? FindOperation(string appName) =>
        _installer.GetActiveOperationForGame(appName);

    private void ApplyOperation(OperationSnapshot? operation)
    {
        if (operation is null)
        {
            if (Game is not null)
                ApplyGameStatus(Game.LocalAppState?.InstallStatus);
            return;
        }

        var presentation = OperationPresenter.Present(operation);
        IsProgressRingVisible = presentation.IsActive;
        IsProgressRingIndeterminate = presentation.IsIndeterminate;
        ProgressValue = presentation.ProgressPercentage;
        IsPrimaryActionEnabled = !presentation.IsActive;
        IsManageEnabled = IsInstalled && !presentation.IsActive;
        IsImportEnabled = IsImportVisible && !presentation.IsActive;

        if (presentation.IsActive)
        {
            PrimaryAction = GamePrimaryAction.None;
            PrimaryActionButtonText = presentation.Headline;
            GameStatusText = presentation.Headline;
        }
        else if (Game is not null)
            ApplyGameStatus(Game.LocalAppState?.InstallStatus);
    }

    private void CheckGameStatus(LauncherGame updatedGame)
    {
        if (updatedGame == null || Game is null || updatedGame.AppName != Game.AppName) return;
        _log.LogInformation("GameInfoPage: Game Status Changed for {Game}", updatedGame.AppTitle);
        _uiDispatcher.TryEnqueue(() =>
        {
            if (Game?.AppName != updatedGame.AppName) return;
            Game = updatedGame;
            ApplyLocalGameDetails(_details?.GetGameDetails(updatedGame.AppName));
            ApplyGameStatus(updatedGame.LocalAppState?.InstallStatus);
            ApplyOperation(FindOperation(updatedGame.AppName));
            ApplyCloudSyncStatus();
            ApplyRunningState();
        });
    }

    private async Task LoadStoreDetails(
        string appName,
        CancellationToken cancellationToken)
    {
        IsDetailsLoading = true;
        StoreProductDetails? details = null;
        try
        {
            if (_details is not null) details = await _details.GetStoreProductDetails(appName, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            _log.LogWarning("Game Info Store details are unavailable");
        }

        _uiDispatcher.TryEnqueue(() =>
        {
            if (cancellationToken.IsCancellationRequested || Game?.AppName != appName) return;
            ApplyStoreDetails(details);
            IsDetailsLoading = false;
        });
    }

    private async Task LoadPlaytime(string appName, CancellationToken cancellationToken)
    {
        long? seconds = null;
        try
        {
            seconds = _details is null ? null : await _details.GetGamePlaytimeSeconds(appName, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            _log.LogWarning("Game Info playtime is unavailable");
        }

        _uiDispatcher.TryEnqueue(() =>
        {
            if (cancellationToken.IsCancellationRequested || Game?.AppName != appName) return;
            TotalPlayTimeText = FormatPlaytime(seconds);
        });
    }

    internal static string FormatPlaytime(long? seconds)
    {
        if (seconds is null or < 0) return UiStrings.Unavailable;
        if (seconds == 0) return UiStrings.ZeroMinutes;
        if (seconds < 60) return UiStrings.LessThanOneMinute;
        var minutes = seconds.Value / 60;
        return minutes < 60 ? UiStrings.Format(UiStrings.PlaytimeMinutesFormat, minutes) : UiStrings.Format(UiStrings.PlaytimeHoursMinutesFormat, minutes / 60, minutes % 60);
    }

    private void ApplyCatalogMetadata(LauncherGame game)
    {
        var details = _details?.GetGameDetails(game.AppName);
        CoverImageUrl = details?.CoverImageUrl ?? game.CoverImageUrl;
        HasCoverImage = !string.IsNullOrWhiteSpace(CoverImageUrl);
        CoverLogoUrl = details?.LogoImageUrl ?? game.LogoImageUrl;
        HeroImageUrl = details?.LandscapeImageUrl ?? game.LandscapeImageUrl;
        HasHeroImage = !string.IsNullOrWhiteSpace(HeroImageUrl);
        Screenshots = [];
        HasScreenshots = false;
        DeveloperName = FirstNonEmpty(details?.DeveloperName, UiStrings.LoadingEllipsis);
        PublisherName = UiStrings.LoadingEllipsis;
        TagsText = string.Empty;
        HasTags = false;
        ReleaseDateText = UiStrings.LoadingEllipsis;
        TotalPlayTimeText = string.Empty;
        WindowsRequirements = [];
        HasWindowsRequirements = false;
        IsStoreDetailsUnavailable = false;
        LaunchNotice = details?.LaunchNotice ?? string.Empty;
        HasLaunchNotice = LaunchNotice.Length > 0;
        ServiceNotice = details?.ServiceNotice ?? string.Empty;
        HasServiceNotice = ServiceNotice.Length > 0;
        ApplyDescription(details?.Description, game.AppTitle);
        ApplyLocalGameDetails(details);
    }

    private void ApplyStoreDetails(StoreProductDetails? details)
    {
        IsStoreDetailsUnavailable = details is null;
        // Epic's store link is known synchronously from the library; Ubisoft's comes from this same
        // fetch, so the link only appears once it completes.
        if (Game is { } game && _details?.GetStorePageUri(game.AppName) is { } refreshedStoreUri &&
            refreshedStoreUri != _storePageUri)
        {
            _storePageUri = refreshedStoreUri;
            OnPropertyChanged(nameof(StorePageUri));
            OnPropertyChanged(nameof(CanViewStore));
        }
        // Providers without developer data (Ubisoft) still name the publisher under the title.
        DeveloperName = GetDetailText(FirstNonEmpty(details?.DeveloperName, details?.PublisherName));
        PublisherName = GetDetailText(details?.PublisherName);
        ReleaseDateText = details?.ReleaseDate?.ToString(UiStrings.ReleaseDateFormat) ?? UiStrings.Unavailable;
        if (details is null) return;

        HeroImageUrl = FirstNonEmpty(
            HeroImageUrl,
            FindImage(details.Images, "featuredMedia", "OfferImageWide"));
        HasHeroImage = !string.IsNullOrWhiteSpace(HeroImageUrl);
        Screenshots = GetScreenshots(details.Images);
        HasScreenshots = Screenshots.Count > 0;
        var tags = details.Tags.Take(8).ToList();
        TagsText = string.Join("  •  ", tags.Select(tag => tag.Name));
        HasTags = tags.Count > 0;
        WindowsRequirements = details.WindowsRequirements;
        HasWindowsRequirements = WindowsRequirements.Count > 0;
        ApplyDescription(
            StoreDescriptionFormatter.ToPlainText(details.LongDescription),
            Game?.AppTitle,
            details.ShortDescription);
    }

    private void ApplyDescription(string? preferred, string? title, string? fallback = null)
    {
        var description = FirstNonEmpty(preferred, fallback);
        if (string.Equals(description, title, StringComparison.OrdinalIgnoreCase))
            description = string.Empty;

        GameDescription = description;
        HasGameDescription = !string.IsNullOrWhiteSpace(description);
    }

    private void ApplyLocalGameDetails(LauncherGameDetails? details)
    {
        InstalledVersion = GetDetailText(details?.InstalledVersion);
        LastUpdatedText = details?.LastUpdatedAt?.ToLocalTime().ToString("g") ?? UiStrings.Unavailable;
    }

    internal static string GetDetailText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? UiStrings.Unavailable : value;

    private static string? FindImage(
        IEnumerable<StoreProductImage> images,
        params string[] preferredTypes)
    {
        foreach (var preferredType in preferredTypes)
        {
            var url = images.FirstOrDefault(image =>
                !image.IsVideo &&
                string.Equals(image.Type, preferredType, StringComparison.OrdinalIgnoreCase))?.Url;
            if (!string.IsNullOrWhiteSpace(url)) return url;
        }

        return null;
    }

    internal static IReadOnlyList<StoreProductImage> GetScreenshots(
        IEnumerable<StoreProductImage> images) => images
        .Where(image =>
            !image.IsVideo &&
            string.Equals(image.Type, "featuredMedia", StringComparison.OrdinalIgnoreCase))
        .DistinctBy(image => image.Url, StringComparer.OrdinalIgnoreCase)
        .Take(8)
        .ToList();

    private static string FirstNonEmpty(string? preferred, string? fallback) =>
        !string.IsNullOrWhiteSpace(preferred) ? preferred : fallback ?? string.Empty;

    private void ApplyGameStatus(InstallState? installState)
    {
        IsProgressRingVisible = false;
        PrimaryAction = GetPrimaryAction(installState);
        // A provider advertises which actions it can perform; unsupported ones stay disabled.
        IsPrimaryActionEnabled = Game is not null && PrimaryAction switch
        {
            GamePrimaryAction.Play => Game.CanLaunch,
            GamePrimaryAction.Install => Game.CanInstall && _installer.Supports(Game.AppName, ActionType.Install),
            GamePrimaryAction.Update => _installer.Supports(Game.AppName, ActionType.Update),
            GamePrimaryAction.Repair => _installer.Supports(Game.AppName, ActionType.Repair),
            _ => false
        };
        PrimaryActionButtonText = PrimaryAction switch
        {
            GamePrimaryAction.Install => UiStrings.Install,
            GamePrimaryAction.Play => UiStrings.Play,
            GamePrimaryAction.Update => UiStrings.Update,
            GamePrimaryAction.Repair => UiStrings.Repair,
            _ => string.Empty
        };
        IsInstalled = PrimaryAction is not GamePrimaryAction.Install and not GamePrimaryAction.None;
        IsManageEnabled = IsInstalled;
        // A store that no longer publishes a download cannot be helped by an import either.
        IsImportVisible = PrimaryAction == GamePrimaryAction.Install && Game?.CanInstall != false;
        IsImportEnabled = IsImportVisible;
        GameStatusText = PrimaryAction switch
        {
            GamePrimaryAction.Install when Game?.IsComingSoon == true => UiStrings.ComingSoon,
            GamePrimaryAction.Play when Game?.CanLaunch == false => UiStrings.Installed,
            _ => GetGameStatusLabel(installState)
        };
    }

    internal static string GetGameStatusLabel(InstallState? installState) => installState switch
    {
        InstallState.Installed => UiStrings.ReadyToPlay,
        InstallState.NeedUpdate => UiStrings.UpdateAvailable,
        InstallState.Broken => UiStrings.RepairRequired,
        InstallState.Playing => UiStrings.Playing,
        InstallState.Installing or InstallState.Updating or InstallState.Repairing => UiStrings.OperationInProgress,
        InstallState.InstallationPaused or InstallState.UpdatingPaused => UiStrings.OperationPaused,
        _ => UiStrings.NotInstalled
    };

    internal static GamePrimaryAction GetPrimaryAction(InstallState? installState) => installState switch
    {
        null or InstallState.NotInstalled => GamePrimaryAction.Install,
        InstallState.Installed => GamePrimaryAction.Play,
        InstallState.NeedUpdate => GamePrimaryAction.Update,
        InstallState.Broken => GamePrimaryAction.Repair,
        _ => GamePrimaryAction.None
    };

    public void OnNavigatedFrom()
    {
        Interlocked.Increment(ref _navigationGeneration);
        UnregisterEventHandlers();
        CancelStoreDetailsRequest();
    }

    private bool CanRunPrimaryAction() => Game is not null &&
        (!_isGameRunning || _details?.AllowsMultipleInstances(Game.AppName) == true) &&
        _cloudSyncStatus == CloudSaveSyncStatus.Idle &&
        GetPrimaryAction(Game.LocalAppState?.InstallStatus) != GamePrimaryAction.None &&
        FindOperation(Game.AppName) is null;

    private bool CanImport(LauncherGame? game) => game is not null &&
        GetPrimaryAction(game.LocalAppState?.InstallStatus) == GamePrimaryAction.Install &&
        FindOperation(game.AppName) is null &&
        _installer.Supports(game.AppName, ActionType.Import);

    private bool CanManage(LauncherGame? game) => game is not null &&
        game.LocalAppState?.InstallStatus is InstallState.Installed or InstallState.NeedUpdate or InstallState.Broken &&
        FindOperation(game.AppName) is null;

    [RelayCommand]
    private void Uninstall()
    {
        if (!CanManage(Game) || !_installer.Supports(Game!.AppName, ActionType.Uninstall)) return;

        var installedGame = Game.LocalAppState;

        if (installedGame == null)
        {
            _log.LogInformation("ProcessNext: Attempting to uninstall not installed game");
            return;
        }

        _installer.AddToQueue(new InstallItem(Game.AppName, ActionType.Uninstall, installedGame.InstallPath));
        _log.LogInformation("GameInfoPage: Added {Game} to Installation Queue", Game.AppTitle);
    }

    [RelayCommand]
    private void VerifyRepair()
    {
        if (!CanManage(Game) || !_installer.Supports(Game!.AppName, ActionType.Repair)) return;

        var installedGame = Game.LocalAppState;

        if (installedGame == null)
        {
            _log.LogInformation("VerifyRepair: Game not installed");
            return;
        }

        _log.LogInformation("GameInfoPage: Queueing verify/repair for {Game}", Game.AppTitle);
        _installer.AddToQueue(new InstallItem(Game.AppName, ActionType.Repair, installedGame.InstallPath));
    }

    /// <summary>Changes the installed languages: a repair that adds and removes language content.</summary>
    [RelayCommand]
    private void ChangeLanguages(IReadOnlyList<string>? languages)
    {
        var game = Game;
        if (languages is not { Count: > 0 } || !CanManage(game) ||
            !_installer.Supports(game!.AppName, ActionType.Repair)) return;
        if (game.LocalAppState is not { } installed) return;
        _log.LogInformation("GameInfoPage: Queueing language change for {Game}", game.AppTitle);
        _installer.AddToQueue(new InstallItem(game.AppName, ActionType.Repair, installed.InstallPath)
        {
            Languages = languages.ToList()
        });
    }

    [RelayCommand]
    private async Task ImportGameAsync()
    {
        var game = Game;
        if (!CanImport(game)) return;
        ActionErrorMessage = string.Empty;

        if (FolderPickerRequested == null)
        {
            ReportFolderPickerUnavailable(game.AppName, ActionType.Import);
            return;
        }

        var folderPath = await PickOperationFolderAsync(game.AppName, ActionType.Import);
        if (string.IsNullOrEmpty(folderPath) || !ReferenceEquals(Game, game) || !CanImport(game)) return;

        try
        {
            if (await _installer.ValidateImportLocation(game.AppName, folderPath) is { } failure)
            {
                _installer.ReportPreparationFailure(game.AppName, ActionType.Import, failure);
                return;
            }
        }
        catch (Exception exception)
        {
            _installer.ReportPreparationFailure(game.AppName, ActionType.Import, exception);
            return;
        }
        if (!ReferenceEquals(Game, game) || !CanImport(game)) return;

        _installer.AddToQueue(new InstallItem(game.AppName, ActionType.Import, folderPath));
    }

    [RelayCommand]
    private async Task MoveGameAsync()
    {
        var game = Game;
        if (!CanManage(game) || !_installer.Supports(game!.AppName, ActionType.Move)) return;
        ActionErrorMessage = string.Empty;

        if (FolderPickerRequested == null)
        {
            ReportFolderPickerUnavailable(game.AppName, ActionType.Move);
            return;
        }

        var folderPath = await PickOperationFolderAsync(game.AppName, ActionType.Move);
        if (string.IsNullOrEmpty(folderPath) || !ReferenceEquals(Game, game) || !CanManage(game)) return;

        try
        {
            var currentPath = game.LocalAppState.InstallPath;
            // Without a name from the store, the installation keeps its folder name in the new parent.
            var folderName = game.StoreFolderName is { } storeName ? InstallPathPolicy.GetDirectoryName(storeName)
                : Path.GetFileName(Path.TrimEndingDirectorySeparator(currentPath));
            var destPath = Path.Combine(folderPath,
                string.IsNullOrEmpty(folderName) ? InstallPathPolicy.GetDirectoryName(game.AppTitle) : folderName);
            _installer.AddToQueue(new InstallItem(game.AppName, ActionType.Move, currentPath)
            {
                MoveLocation = destPath
            });
        }
        catch (Exception exception)
        {
            _installer.ReportPreparationFailure(game.AppName, ActionType.Move, exception);
        }
    }

    private void ReportFolderPickerUnavailable(string appName, ActionType action) =>
        _installer.ReportPreparationFailure(appName, action, new OperationFailure(
            OperationFailureKind.Unknown, "folder_picker_unavailable", UiStrings.TheFolderPickerCouldNotBeOpened,
            UiStrings.RestartCrimsonAndTryAgain, false));

    private async Task<string?> PickOperationFolderAsync(string appName, ActionType action)
    {
        try
        {
            return await FolderPickerRequested!.Invoke();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            _installer.ReportPreparationFailure(appName, action, exception);
            return null;
        }
    }

    public void Cleanup()
    {
        UnregisterEventHandlers();
        CancelStoreDetailsRequest();
    }
}

