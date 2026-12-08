using System;
using System.ComponentModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crimson.Core;
using Crimson.Resources;
using Crimson.Updates;

namespace Crimson.ViewModels;

/// <summary>Presents <see cref="UpdateService"/> in Settings: status text, the one primary action and the auto-check preference.</summary>
public sealed partial class UpdatesViewModel : ObservableObject
{
    private readonly UpdateService _service;
    private readonly SettingsManager _settings;
    private readonly Func<UpdateBlock> _getBlock;
    private UpdateBlock _block;

    public UpdatesViewModel(UpdateService service, SettingsManager settings, Func<UpdateBlock> getBlock)
    {
        _service = service;
        _settings = settings;
        _getBlock = getBlock;
        _service.PropertyChanged += ServiceChanged;
    }

    /// <summary>Raised after the helper has been started; the shell must exit so it can replace the files.</summary>
    public event Action? ExitRequested;

    /// <summary>Packaged builds are updated by Windows, so the section is hidden there.</summary>
    public bool IsAvailable => _service.Support != UpdateSupport.Packaged;

    public string VersionText => UiStrings.Format(UiStrings.UpdateVersionFormat, _service.CurrentVersion);

    public bool AutoCheckForUpdates
    {
        get => _settings.AutoCheckForUpdates;
        set
        {
            if (_settings.AutoCheckForUpdates == value) return;
            _settings.AutoCheckForUpdates = value;
            OnPropertyChanged();
            _ = SaveAsync();
        }
    }

    public string StatusText
    {
        get
        {
            var version = _service.Available?.Version.ToString() ?? string.Empty;
            return _service.State switch
            {
                UpdateState.Checking => UiStrings.UpdateChecking,
                UpdateState.UpToDate => UiStrings.UpdateUpToDate,
                UpdateState.Available when _service.Support == UpdateSupport.FolderNotWritable =>
                    UiStrings.Format(UiStrings.UpdateAvailableFormat, version) + " " + UiStrings.UpdateFolderNotWritable,
                UpdateState.Available => UiStrings.Format(UiStrings.UpdateAvailableFormat, version),
                UpdateState.Downloading => UiStrings.Format(UiStrings.UpdateDownloadingFormat, version, (int)(_service.Progress * 100)),
                UpdateState.ReadyToInstall => _block switch
                {
                    UpdateBlock.Operations => UiStrings.UpdateBusyOperations,
                    UpdateBlock.RunningGame => UiStrings.UpdateBusyGameRunning,
                    _ => UiStrings.Format(UiStrings.UpdateReadyFormat, version)
                },
                UpdateState.Installing => UiStrings.UpdateInstalling,
                UpdateState.Failed => _service.Failure switch
                {
                    UpdateFailure.Verification => UiStrings.UpdateVerificationFailed,
                    UpdateFailure.Download => UiStrings.UpdateDownloadFailed,
                    UpdateFailure.Install => UiStrings.UpdateInstallFailed,
                    _ => UiStrings.UpdateCheckFailed
                },
                _ => string.Empty
            };
        }
    }

    public string ActionText => _service.State switch
    {
        UpdateState.Available when _service.Support == UpdateSupport.FolderNotWritable => UiStrings.UpdateViewRelease,
        UpdateState.Available => UiStrings.UpdateDownload,
        UpdateState.Downloading => UiStrings.Cancel,
        UpdateState.ReadyToInstall => UiStrings.UpdateRestart,
        UpdateState.Failed when _service.Available is not null && _service.Failure != UpdateFailure.Check =>
            UiStrings.TryAgain,
        _ => UiStrings.UpdateCheckNow
    };

    public bool CanAct => _service.State switch
    {
        UpdateState.Checking or UpdateState.Installing => false,
        _ => true
    };

    public bool IsProgressVisible => _service.State == UpdateState.Downloading;

    /// <summary>Percent complete, 0 to 100.</summary>
    public double ProgressValue => _service.Progress * 100;

    /// <summary>Plain release notes for the available version; empty when there is none.</summary>
    public string ReleaseNotes => _service.Available?.Notes ?? string.Empty;

    public bool HasReleaseNotes => !string.IsNullOrWhiteSpace(ReleaseNotes);

    /// <summary>All of Crimson's releases, for the "Release notes" link when no newer version is known.</summary>
    public static readonly Uri ReleasesPage = new("https://github.com/Foxtrot47/Crimson/releases");

    public Uri? ReleasePage => _service.Available?.PageUrl;

    /// <summary>Asks the shell to open the release page in the browser.</summary>
    public event Action<Uri>? OpenReleasePageRequested;

    [RelayCommand]
    private void OpenReleasePage()
    {
        OpenReleasePageRequested?.Invoke(ReleasePage ?? ReleasesPage);
    }

    [RelayCommand]
    private async Task PrimaryAction()
    {
        RefreshBlock();
        // While a download or game blocks the restart the status text says why; the button stays pressable
        // so the block is re-evaluated once the user has dealt with it.
        if (!CanAct || _service.State == UpdateState.ReadyToInstall && _block != UpdateBlock.None) return;
        switch (_service.State)
        {
            case UpdateState.Available or UpdateState.Failed when _service.Available is not null &&
                                                                  _service.Failure != UpdateFailure.Check &&
                                                                  _service.Support == UpdateSupport.FolderNotWritable:
                OpenReleasePage();
                break;
            case UpdateState.Available or UpdateState.Failed when _service.Available is not null &&
                                                                  _service.Failure != UpdateFailure.Check:
                await _service.DownloadAsync();
                break;
            case UpdateState.Downloading:
                _service.CancelDownload();
                break;
            case UpdateState.ReadyToInstall:
                if (_service.Install()) ExitRequested?.Invoke();
                break;
            default:
                await _service.CheckAsync();
                break;
        }
    }

    /// <summary>Re-evaluates whether Crimson can exit now; call when the page is shown.</summary>
    public void RefreshBlock()
    {
        var block = _service.State == UpdateState.ReadyToInstall ? _getBlock() : UpdateBlock.None;
        if (block == _block) return;
        _block = block;
        RaiseStatusChanged();
    }

    private async Task SaveAsync()
    {
        try { await _settings.SaveSettings(); }
        catch (Exception) { _settings.AutoCheckForUpdates = !_settings.AutoCheckForUpdates; OnPropertyChanged(nameof(AutoCheckForUpdates)); }
    }

    private void ServiceChanged(object? sender, PropertyChangedEventArgs args)
    {
        RefreshBlock();
        RaiseStatusChanged();
    }

    private void RaiseStatusChanged()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ActionText));
        OnPropertyChanged(nameof(CanAct));
        OnPropertyChanged(nameof(IsProgressVisible));
        OnPropertyChanged(nameof(ProgressValue));
        OnPropertyChanged(nameof(ReleaseNotes));
        OnPropertyChanged(nameof(HasReleaseNotes));
        OnPropertyChanged(nameof(ReleasePage));
    }
}
