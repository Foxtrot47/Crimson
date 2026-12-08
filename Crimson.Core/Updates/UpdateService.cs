using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Crimson.Core;
using Serilog;

namespace Crimson.Updates;

/// <summary>
/// Checks for, downloads and starts installing a newer portable build. State changes are published
/// on the UI dispatcher so views can bind to it from any calling thread.
/// </summary>
public sealed class UpdateService : ObservableObject
{
    public static readonly TimeSpan AutomaticCheckInterval = TimeSpan.FromHours(24);

    private readonly IUpdateSource _source;
    private readonly UpdateDownloader _downloader;
    private readonly IUpdateInstaller _installer;
    private readonly SettingsManager _settings;
    private readonly IUiDispatcher _dispatcher;
    private readonly ILogger _logger;
    private readonly string _workDirectory;
    private readonly string _failureMarkerPath;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _workGate = new(1, 1);
    private bool _cleanedUp;
    private CancellationTokenSource? _downloadCancellation;
    private string? _stagedDirectory;
    private double _lastReportedProgress = -1;

    public UpdateService(
        IUpdateSource source,
        UpdateDownloader downloader,
        IUpdateInstaller installer,
        SettingsManager settings,
        IUiDispatcher dispatcher,
        ILogger logger,
        ReleaseVersion currentVersion,
        string workDirectory,
        string failureMarkerPath,
        TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(failureMarkerPath);
        _source = source;
        _downloader = downloader;
        _installer = installer;
        _settings = settings;
        _dispatcher = dispatcher;
        _logger = logger;
        CurrentVersion = currentVersion;
        _workDirectory = workDirectory;
        _failureMarkerPath = failureMarkerPath;
        _clock = clock ?? TimeProvider.System;
    }

    public ReleaseVersion CurrentVersion { get; }
    public UpdateSupport Support => _installer.Support;
    public UpdateState State { get; private set; }
    public UpdateFailure Failure { get; private set; }
    public UpdateRelease? Available { get; private set; }

    /// <summary>Download progress from 0 to 1.</summary>
    public double Progress { get; private set; }

    /// <summary>
    /// Raised when an automatic check finds a release that will not be downloaded on its own, such as
    /// when the install folder is read-only. Not raised for checks the user starts.
    /// </summary>
    public event Action<UpdateRelease>? UpdateFound;

    public event Action<UpdateRelease>? DownloadStarted;
    public event Action<UpdateRelease>? DownloadCompleted;
    public event Action<UpdateFailure>? DownloadFailed;

    /// <summary>
    /// Looks for a newer release. Automatic checks honor the user's preference, run at most once per
    /// <see cref="AutomaticCheckInterval"/>, stay silent when they fail, and download what they find.
    /// </summary>
    public async Task CheckAsync(bool automatic = false)
    {
        if (Support == UpdateSupport.Packaged) return;
        if (automatic && !IsAutomaticCheckDue()) return;
        if (!TryBegin(UpdateState.Checking, s => s is UpdateState.Idle or UpdateState.UpToDate or UpdateState.Available or UpdateState.Failed)) return;

        UpdateRelease? latest;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            latest = await _source.GetLatestAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.Warning(exception, "Update check failed");
            if (automatic) Publish(Available is null ? UpdateState.Idle : UpdateState.Available);
            else Publish(UpdateState.Failed, UpdateFailure.Check);
            return;
        }

        await RecordCheckAsync().ConfigureAwait(false);
        if (latest is not null && latest.Version > CurrentVersion)
        {
            Publish(UpdateState.Available, available: latest);
            if (!automatic) return;
            if (Support == UpdateSupport.Supported) await DownloadAsync().ConfigureAwait(false);
            else UpdateFound?.Invoke(latest);
        }
        else
        {
            Publish(UpdateState.UpToDate, available: null);
        }
    }

    public async Task DownloadAsync()
    {
        if (Support != UpdateSupport.Supported) return;
        UpdateRelease release;
        CancellationTokenSource cancellation;
        // The claim on the download is made in one step so two callers can never both start one.
        lock (_gate)
        {
            if (Available is not { } available ||
                State is not (UpdateState.Available or UpdateState.Failed)) return;
            release = available;
            cancellation = _downloadCancellation = new CancellationTokenSource();
            State = UpdateState.Downloading;
            Failure = UpdateFailure.None;
            Progress = 0;
            _lastReportedProgress = -1;
        }

        Notify();
        DownloadStarted?.Invoke(release);
        try
        {
            string staged;
            await _workGate.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                CleanUpLocked();
                staged = await _downloader.PrepareAsync(
                    release, _workDirectory, new DownloadProgress(this), cancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                _workGate.Release();
            }
            lock (_gate) _stagedDirectory = staged;
            Publish(UpdateState.ReadyToInstall, progress: 1);
            DownloadCompleted?.Invoke(release);
        }
        // A timeout surfaces as a cancellation too, but only the user's Cancel is a quiet return to "available".
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Publish(UpdateState.Available, progress: 0);
        }
        catch (UpdateVerificationException exception)
        {
            _logger.Warning(exception, "Update {Version} failed verification", release.Version);
            Publish(UpdateState.Failed, UpdateFailure.Verification, progress: 0);
            DownloadFailed?.Invoke(UpdateFailure.Verification);
        }
        catch (Exception exception)
        {
            _logger.Warning(exception, "Update {Version} could not be downloaded", release.Version);
            Publish(UpdateState.Failed, UpdateFailure.Download, progress: 0);
            DownloadFailed?.Invoke(UpdateFailure.Download);
        }
        finally
        {
            lock (_gate) _downloadCancellation = null;
            cancellation.Dispose();
        }
    }

    public void CancelDownload()
    {
        lock (_gate) _downloadCancellation?.Cancel();
    }

    /// <summary>
    /// Starts the helper that swaps in the downloaded build. Returns true when the caller must now exit
    /// so the helper can replace the files.
    /// </summary>
    public bool Install() => TryLaunch(restart: true);

    /// <summary>
    /// Called as Crimson really exits: installs a downloaded update without starting Crimson again, so the
    /// next launch is already the new version. Does nothing when no update is waiting.
    /// </summary>
    public void InstallOnExit() => _ = TryLaunch(restart: false);

    private bool TryLaunch(bool restart)
    {
        string staged;
        // Claimed in one step so Install and InstallOnExit can never start two helpers.
        lock (_gate)
        {
            if (State != UpdateState.ReadyToInstall || _stagedDirectory is not { } directory ||
                !Directory.Exists(directory)) return false;
            staged = directory;
            State = UpdateState.Installing;
            Failure = UpdateFailure.None;
        }

        Notify();
        try
        {
            _installer.Launch(staged, restart);
            return true;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not start the update helper");
            Publish(UpdateState.Failed, UpdateFailure.Install);
            return false;
        }
    }

    /// <summary>Removes downloads left by an earlier run. Call once at startup, before any new download.</summary>
    public void CleanUp()
    {
        _workGate.Wait();
        try { CleanUpLocked(); }
        finally { _workGate.Release(); }
    }

    /// <summary>Runs once per session, under <c>_workGate</c>; whichever of startup and the first download comes first does it.</summary>
    private void CleanUpLocked()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        try
        {
            if (Directory.Exists(_workDirectory)) Directory.Delete(_workDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.Debug(exception, "Update leftovers could not be removed yet");
        }
    }

    /// <summary>A failure the update helper recorded before restoring the previous build, or null.</summary>
    public string? TakeInstallFailure()
    {
        try
        {
            if (!File.Exists(_failureMarkerPath)) return null;
            var text = File.ReadAllText(_failureMarkerPath).Trim();
            File.Delete(_failureMarkerPath);
            return text.Length == 0 ? "The update could not be installed." : text;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool IsAutomaticCheckDue() =>
        _settings.AutoCheckForUpdates &&
        (_settings.LastUpdateCheck is not { } last || _clock.GetUtcNow() - last >= AutomaticCheckInterval);

    private async Task RecordCheckAsync()
    {
        _settings.LastUpdateCheck = _clock.GetUtcNow();
        try { await _settings.SaveSettings().ConfigureAwait(false); }
        catch (Exception exception) { _logger.Debug(exception, "Could not remember the last update check"); }
    }

    private bool TryBegin(UpdateState next, Func<UpdateState, bool> allowedFrom)
    {
        lock (_gate)
        {
            if (!allowedFrom(State)) return false;
            State = next;
            Failure = UpdateFailure.None;
        }
        Notify();
        return true;
    }

    private void Publish(
        UpdateState state,
        UpdateFailure failure = UpdateFailure.None,
        UpdateRelease? available = null,
        double? progress = null)
    {
        lock (_gate)
        {
            State = state;
            Failure = failure;
            // Callers that leave the release unchanged pass nothing; a check result replaces it, even with null.
            if (available is not null || state == UpdateState.UpToDate) Available = available;
            if (progress is { } value) Progress = value;
        }
        Notify();
    }

    private void Notify() => _dispatcher.TryEnqueue(() =>
    {
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(Failure));
        OnPropertyChanged(nameof(Available));
        OnPropertyChanged(nameof(Progress));
    });

    private void ReportProgress(double value)
    {
        lock (_gate)
        {
            // About one notification per percent keeps the UI thread free during a large download.
            if (value < 1 && value - _lastReportedProgress < 0.01) return;
            _lastReportedProgress = value;
            Progress = value;
        }
        _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(Progress)));
    }

    private sealed class DownloadProgress(UpdateService owner) : IProgress<double>
    {
        public void Report(double value) => owner.ReportProgress(value);
    }
}
