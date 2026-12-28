using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Crimson.Resources;
using Crimson.Utils;
using Serilog;

namespace Crimson.Providers.Ea;

public interface IEaInstallPlatform
{
    Task<IReadOnlyList<string>> FindInstallFoldersAsync(CancellationToken ct);
    Task RunTouchupAsync(EaManifest manifest, EaInstalledGame installed, ActionType action, CancellationToken ct);
    /// <summary>Gives a folder inside a game back the permissions of the game's own folder, which needs administrator approval.</summary>
    Task UnlockFolderAsync(string folder, CancellationToken ct);
    /// <summary>
    /// Runs the uninstaller EA's setup registered for this game or add-on, if there is one. A game's deletes the whole folder and asks
    /// about saved games itself. False when the user stopped it.
    /// </summary>
    Task<bool> RunCleanupAsync(EaInstalledGame installed, CancellationToken ct);
}

internal sealed class EaOperationException(OperationFailure failure) : Exception(failure.Code)
{
    public OperationFailure Failure { get; } = failure;
}

public sealed class EaInstallManager : ILauncherInstaller, IInstallLanguageSource, IInstallImportSource, IInstallAddonSource, IAsyncDisposable
{
    private const double MiB = 1024d * 1024d;
    private const string TemporaryPattern = ".crimson-ea-*.tmp";
    private const string SetupFolder = "__Installer";
    /// <summary>Folders EA's setup and PunkBuster add beside the package's own files.</summary>
    private static readonly string[] s_setupFolders = ["Support", "pb"];
    private static readonly TimeSpan s_rateSampleInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_listingLifetime = TimeSpan.FromMinutes(2);
    private readonly EaAuthentication _auth;
    private readonly EaCatalog _catalog;
    private readonly EaApi _api;
    private readonly HttpClient _cdn;
    private readonly EaInstalledStore _store;
    private readonly IEaInstallPlatform _platform;
    private readonly IGameShortcutManager _shortcuts;
    private readonly Func<string, LauncherGame?> _findGame;
    private readonly Func<string, bool> _isRunning;
    private readonly IInstallPermissionChecker _permissions;
    private readonly IFileSystemVolumeResolver _volumes;
    private readonly ILogger _log;
    private readonly object _sync = new();
    private readonly Queue<Job> _queue = [];
    private readonly List<InstallItem> _history = [];
    private Job? _current;
    private Task _worker = Task.CompletedTask;
    private bool _working;
    private bool _stopping;
    private bool _pendingLoaded;
    private ArchiveListing? _listing;
    private string PendingPath => Path.Combine(_store.ProviderRoot, "pending.json");
    internal TimeSpan CdnRequestTimeout { get; set; } = EaRangeStream.DefaultRequestTimeout;
    internal TimeSpan CdnRetryDelay { get; set; } = EaRangeStream.DefaultRetryDelay;

    public EaInstallManager(EaAuthentication auth, EaCatalog catalog, EaApi api, HttpClient cdn, EaInstalledStore store,
        IEaInstallPlatform platform, IGameShortcutManager shortcuts, Func<string, LauncherGame?> findGame,
        Func<string, bool> isRunning, ILogger log, IInstallPermissionChecker? permissions = null,
        IFileSystemVolumeResolver? volumes = null)
    {
        _auth = auth; _catalog = catalog; _api = api; _cdn = cdn; _store = store; _platform = platform;
        _shortcuts = shortcuts; _findGame = findGame; _isRunning = isRunning; _log = log;
        _permissions = permissions ?? new FileSystemInstallPermissionChecker();
        _volumes = volumes ?? new FileSystemVolumeResolver();
        auth.StatusChanged += status =>
        {
            if (status is not (AuthenticationStatus.LoggedOut or AuthenticationStatus.LoginFailed)) return;
            Job[] queued;
            lock (_sync)
            {
                if (_current is { Finished: false } current)
                {
                    current.AccountChanged = true;
                    current.Cancellation.Cancel();
                }
                queued = _queue.ToArray();
                _queue.Clear();
            }
            foreach (var job in queued)
            {
                Finish(job.Item, ActionStatus.Cancelled);
                job.Dispose();
            }
        };
    }

    public bool Supports(ActionType action) => action is ActionType.Install or ActionType.Import or ActionType.Uninstall
        or ActionType.Verify or ActionType.Repair or ActionType.Update or ActionType.Move;
    public bool SupportsPause => true;
    public bool SupportsShortcuts => true;
    public InstallItem? CurrentInstall { get { lock (_sync) return _current?.Item; } }
    public OperationSnapshot? CurrentOperation => CurrentInstall is { } item ? OperationSnapshot.From(item) : null;
    public event Action<InstallItem>? InstallationStatusChanged;
    public event Action<InstallItem>? InstallProgressUpdate;
    public event Action<OperationSnapshot>? OperationUpdated;
    public event Action<OperationSnapshot>? TransferRatesUpdated;
    public event Action<OperationSnapshot>? OperationError;
    public IReadOnlyList<OperationSnapshot> GetQueueOperations() { lock (_sync) return _queue.Select(job => OperationSnapshot.From(job.Item)).ToArray(); }
    public IReadOnlyList<OperationSnapshot> GetHistoryOperations() { lock (_sync) return _history.Select(OperationSnapshot.From).ToArray(); }
    public List<string> GetQueueItemNames() { lock (_sync) return _queue.Select(job => job.Item.AppName).ToList(); }
    public List<string> GetHistoryItemsNames() { lock (_sync) return _history.Select(item => item.AppName).ToList(); }
    public OperationSnapshot? GetActiveOperationForGame(string appName)
    {
        var id = EaLauncherProvider.NativeId(appName);
        lock (_sync)
        {
            var item = _current is { } current && IsFor(current.Item, id) ? current.Item
                : _queue.FirstOrDefault(job => IsFor(job.Item, id))?.Item;
            return item is null || !OperationSnapshot.From(item).IsActive ? null : OperationSnapshot.From(item);
        }
    }
    /// <summary>Whether a job changes this offer, or an add-on in its folder.</summary>
    private bool IsFor(InstallItem item, string offerId)
    {
        var id = EaLauncherProvider.NativeId(item.AppName);
        return id == offerId || EaAddons.GameOf(id, _catalog, _store) == offerId;
    }
    public bool TryAddToQueue(InstallItem item) => Enqueue(item, paused: false);
    private bool Enqueue(InstallItem item, bool paused)
    {
        EaLauncherProvider.NativeId(item.AppName);
        var owner = _auth.Session?.Identity.UserId;
        if (!Supports(item.Action) || owner is null) return false;
        // A restored job waits for the user anyway, and dropping it here would lose it.
        if (!paused && _isRunning(item.AppName))
        {
            ReportPreparationFailure(item.AppName, item.Action, GameRunningFailure());
            return false;
        }
        lock (_sync)
        {
            if (_stopping || _current?.Item.AppName == item.AppName && OperationSnapshot.From(_current.Item).IsActive ||
                _queue.Any(job => job.Item.AppName == item.AppName)) return false;
            item.Status = paused ? ActionStatus.Paused : ActionStatus.Pending;
            item.Phase = OperationPhase.Queued;
            item.CreatedTime = DateTime.UtcNow;
            _queue.Enqueue(new Job(item, owner, _auth.Generation, paused));
        }
        Publish(item);
        StartWorker();
        return true;
    }
    public void AddToQueue(InstallItem item) => TryAddToQueue(item);
    private void StartWorker()
    {
        lock (_sync)
        {
            if (_working || _stopping || _queue.Count == 0) return;
            _working = true;
            _worker = Task.Run(ProcessQueueAsync);
        }
    }
    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            Job job;
            lock (_sync)
            {
                if (_stopping || _queue.Count == 0) { _working = false; return; }
                _current = job = _queue.Dequeue();
            }
            try { await RunAsync(job); }
            finally
            {
                DeletePending(job.Item);
                lock (_sync) { _current = null; job.Dispose(); }
            }
            if (job.Item is { Action: ActionType.Install, Status: ActionStatus.Failed or ActionStatus.Cancelled }) CancelQueuedAddons(job.Item);
        }
    }
    /// <summary>Add-ons queued together with their game cannot be installed without it.</summary>
    private void CancelQueuedAddons(InstallItem game)
    {
        var id = EaLauncherProvider.NativeId(game.AppName);
        var cancelled = new List<Job>();
        lock (_sync)
        {
            foreach (var job in _queue.ToArray())
            {
                _queue.Dequeue();
                if (job.Item.Action == ActionType.Install && job.Item.AppName != game.AppName && IsFor(job.Item, id)) cancelled.Add(job);
                else _queue.Enqueue(job);
            }
        }
        foreach (var job in cancelled)
        {
            Finish(job.Item, ActionStatus.Cancelled);
            job.Dispose();
        }
    }
    private async Task RunAsync(Job job)
    {
        try
        {
            await EaFile.WriteAtomicAsync(PendingPath, JsonSerializer.Serialize(PendingOperation.From(job), EaJsonContext.Default.PendingOperation),
                job.Cancellation.Token);
            Publish(job.Item);
            // A restored job can stay paused for hours; it must not hold a thread meanwhile.
            await job.Pause.WaitAsync(job.Cancellation.Token);
            Check(job);
            if (_isRunning(job.Item.AppName)) throw new EaOperationException(GameRunningFailure());
            SetPhase(job, OperationPhase.Preparing);
            await ExecuteAsync(job);
            Finish(job, ActionStatus.Success);
        }
        catch (OperationCanceledException) when (job.UserCancelled)
        {
            await RemoveCancelledInstallAsync(job.Item);
            Finish(job, ActionStatus.Cancelled);
        }
        catch (Exception) when (_stopping && !job.AccountChanged)
        {
            // Shutdown: pending.json stays so the next start restores the operation paused.
            Finish(job, ActionStatus.Paused);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Timeouts and dropped connections are failures the user can retry, never a silent cancellation.
            _log.Warning("EA installation operation failed ({ErrorType})", error.GetType().Name);
            job.Item.Failure = job.AccountChanged ? AccountChangedFailure() : OperationFailureClassifier.Classify(error);
            Finish(job, ActionStatus.Failed);
        }
    }
    private void DeletePending(InstallItem item)
    {
        try { if (item.Status != ActionStatus.Paused && File.Exists(PendingPath)) File.Delete(PendingPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.Warning("EA pending-operation cleanup failed ({ErrorType})", error.GetType().Name);
        }
    }

    private async Task ExecuteAsync(Job job)
    {
        await _store.LoadAsync(job.Cancellation.Token);
        var installed = _store.Find(EaLauncherProvider.NativeId(job.Item.AppName));
        switch (job.Item.Action)
        {
            case ActionType.Import when installed is not null:
                throw new InvalidDataException("This EA installation is already recorded.");
            case ActionType.Uninstall or ActionType.Move or ActionType.Verify:
                await ExecuteRecordedAsync(job, installed ?? throw new InvalidDataException("The EA installation is not recorded."));
                return;
            default:
                await ExecutePackageAsync(job, installed);
                return;
        }
    }

    private Task ExecuteRecordedAsync(Job job, EaInstalledGame installed)
    {
        if (job.Item.Action != ActionType.Verify) RequireExclusiveFolder(installed.InstallPath, installed.GameOfferId);
        job.Item.Location = installed.InstallPath;
        return job.Item.Action switch
        {
            ActionType.Uninstall => UninstallAsync(job, installed),
            ActionType.Move => MoveAsync(job, installed),
            _ => VerifyAsync(job, installed)
        };
    }

    /// <summary>Install, import, repair and update: compares the folder with EA's current package and writes what differs.</summary>
    private async Task ExecutePackageAsync(Job job, EaInstalledGame? installed)
    {
        var ct = job.Cancellation.Token;
        var offer = await _catalog.RequireOfferAsync(job.Item.AppName, ct);
        if (!offer.CanInstall) throw new InvalidDataException("This EA offer has no supported Windows package.");
        if (job.Item.Action is ActionType.Repair or ActionType.Update && installed is null)
            throw new InvalidDataException("The EA installation is not recorded.");
        var game = offer.IsAddon ? RequireReadyGame(offer) : null;
        var recorded = game ?? installed;
        var root = EaPaths.Root(recorded?.InstallPath ?? job.Item.Location);
        RequireExclusiveFolder(root, game?.OfferId ?? offer.OfferId);
        job.Item.Location = root;
        PrepareRoot(root, job.Item.Action, isRecorded: recorded is not null);
        using var archive = await OpenArchiveAsync(offer, ct,
            bytes => RecordDownload(job.Item, bytes),
            () => Check(job), job.Pause);
        var transfer = SelectPackage(job, archive, offer.OfferId, root, installed, game);
        // An import is recorded only once it finishes: one that stops early can simply be started again.
        if (transfer.IsImport) await RequireInstalledManifestAsync(root, offer, ct);
        else
        {
            // Claiming every absent path before the first write means a crash between moving a file into place and the
            // next save cannot leave a game file the record does not own; ownership of paths never written is withdrawn
            // again when the job stops.
            await SaveOwnershipAsync(transfer, RequireNoConflicts(transfer), ct);
        }
        job.Item.TotalWriteSizeBytes = transfer.Files.Sum(file => file.Size);
        job.Item.TotalWriteSizeMb = job.Item.TotalWriteSizeBytes / MiB;
        job.Item.TotalDownloadSizeBytes = transfer.Entries.Sum(entry => entry.CompressedLength);
        job.Item.TotalDownloadSizeMiB = job.Item.TotalDownloadSizeBytes / MiB;
        archive.EnableTransfer();
        try { await TransferFilesAsync(transfer); }
        catch when (!transfer.IsImport)
        {
            await WithdrawUnwrittenClaimsAsync(transfer);
            throw;
        }
        await FinishPackageAsync(transfer);
    }

    /// <summary>The installed game an add-on goes into. EA's add-on setup refuses to run until the game's own setup has.</summary>
    private EaInstalledGame RequireReadyGame(EaOffer addon) =>
        _store.Find(EaAddons.GameOf(addon.OfferId, _catalog, _store)) is { BaseOfferId: null, NeedsRepair: false, SetupPending: false } game
            ? game
            : throw new EaOperationException(new OperationFailure(OperationFailureKind.Storage, "ea_addon_needs_game",
                UiStrings.InstallOrRepairTheGameBeforeChangingDLC, UiStrings.RetryTheOperationIfItFailsAgainReportTheProblem, true));

    private void PrepareRoot(string root, ActionType action, bool isRecorded)
    {
        if (action == ActionType.Import)
        {
            // Import only reads the folder, so a game the user cannot write to (Program Files) is still importable.
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException("The EA installation folder is missing.");
            return;
        }
        var existed = Directory.Exists(root);
        if (action == ActionType.Install && !isRecorded && existed && Directory.EnumerateFileSystemEntries(root).Any())
            throw new EaOperationException(new OperationFailure(OperationFailureKind.Storage, "ea_folder_not_empty",
                UiStrings.EaFolderNotEmpty, UiStrings.ChooseTheFolderContainingTheGameFilesThenImportAgain, false));
        Directory.CreateDirectory(root);
        RequireWritePermission(root, removeEmptyIfFailed: !existed);
        DeleteTemporaryFiles(root);
    }

    private static PackageTransfer SelectPackage(Job job, EaArchive archive, string offerId, string root, EaInstalledGame? installed,
        EaInstalledGame? game)
    {
        var locale = archive.Manifest.ResolveLocale(job.Item.Languages?.FirstOrDefault() ?? (installed ?? game)?.Locale ??
            (job.Item.Action == ActionType.Import ? InstalledLocale(archive, root) : CultureInfo.CurrentUICulture.Name));
        var entries = archive.Manifest.SelectFiles(archive.Zip, locale);
        if (entries.Count == 0) throw new InvalidDataException("The EA package has no installable files.");
        var files = entries.Select(entry => new EaInstalledFile(EaPaths.Relative(entry.FullName), entry.Length, entry.Crc32)).ToArray();
        var previous = installed?.Files ?? [];
        var owned = previous.Where(file => file.IsOwned).Select(file => EaPaths.Relative(file.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new PackageTransfer(job, archive, previous)
        {
            Entries = entries,
            Files = files,
            Owned = owned,
            // The folder of an imported game can already hold the add-on, whose paths nothing else uses.
            Replaceable = game is null ? owned : files.Select(file => file.Path).Concat(owned).ToHashSet(StringComparer.OrdinalIgnoreCase),
            Tracked = files.Concat(previous).DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray(),
            Record = new EaInstalledGame
            {
                OfferId = offerId,
                BaseOfferId = game?.OfferId,
                InstallPath = root,
                ManifestPath = archive.ManifestPath,
                Locale = locale,
                Version = archive.Manifest.Version,
                InstalledAt = installed?.InstalledAt ?? DateTimeOffset.UtcNow,
                NeedsRepair = true,
                SetupPending = job.Item.Action != ActionType.Import,
                InstallPending = installed?.InstallPending ?? job.Item.Action == ActionType.Install
            }
        };
    }

    /// <summary>
    /// The language whose files are in the folder: the fewest missing, then the most present. Without a difference, the display language.
    /// </summary>
    private static string InstalledLocale(EaArchive archive, string root)
    {
        var manifest = archive.Manifest;
        var present = archive.Zip.Entries.Select(entry => entry.FullName).Where(name => File.Exists(Path.Combine(root, name)))
            .ToHashSet(StringComparer.Ordinal);
        return manifest.Locales.Prepend(manifest.ResolveLocale(CultureInfo.CurrentUICulture.Name)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(locale => (Locale: locale, Files: manifest.SelectFiles(archive.Zip, locale)))
            .OrderBy(choice => choice.Files.Count(file => !present.Contains(file.FullName)))
            .ThenByDescending(choice => choice.Files.Count)
            .First().Locale;
    }

    /// <summary>
    /// Rejects collisions before new paths are recorded as owned, so a failed update cannot cause a later repair or
    /// uninstall to overwrite or delete the user's unrelated files.
    /// </summary>
    /// <returns>The paths this job may claim: the ones it owns already and the ones nothing occupies.</returns>
    private HashSet<string> RequireNoConflicts(PackageTransfer transfer)
    {
        var claims = new HashSet<string>(transfer.Owned, StringComparer.OrdinalIgnoreCase);
        foreach (var file in transfer.Files)
        {
            Check(transfer.Job);
            PrepareDestination(transfer.Root, file.Path, transfer.Replaceable, replaceConflicts: false);
            if (!File.Exists(Path.Combine(transfer.Root, file.Path))) claims.Add(file.Path);
        }
        return claims;
    }

    private async Task TransferFilesAsync(PackageTransfer transfer)
    {
        var job = transfer.Job;
        await using var sampler = transfer.IsImport ? null
            : new Timer(_ => SampleRates(job.Item), null, s_rateSampleInterval, s_rateSampleInterval);
        for (var index = 0; index < transfer.Files.Length; index++)
        {
            Check(job);
            var file = transfer.Files[index];
            var path = EaPaths.Resolve(transfer.Root, file.Path);
            var exists = File.Exists(path);
            // A file that is not there yet has nothing to verify; switching phase for it would restart the transfer rates.
            if (transfer.IsImport || exists) SetPhase(job, OperationPhase.Verifying);
            // An outdated or damaged file of the imported game is still the game's: repair replaces it, uninstall removes it.
            if (transfer.IsImport && exists) transfer.Owned.Add(file.Path);
            if (EaArchive.VerifyFile(path, file.Size, file.Crc32, job.Cancellation.Token, () => Check(job)))
            {
                job.CompletedBytes += file.Size;
                Progress(job);
                continue;
            }
            transfer.DamagedFiles++;
            if (transfer.IsImport) job.CompletedBytes += file.Size;
            else
            {
                await UnlockSetupFolderAsync(transfer, file.Path);
                WriteFile(transfer, index);
            }
        }
    }

    private async Task UnlockSetupFolderAsync(PackageTransfer transfer, string relative)
    {
        if (transfer.SetupFolderUnlocked || !relative.StartsWith(SetupFolder + "/", StringComparison.OrdinalIgnoreCase)) return;
        await UnlockSetupFolderAsync(transfer.Root, transfer.Job.Cancellation.Token);
        transfer.SetupFolderUnlocked = true;
    }

    /// <summary>EA's setup runs as administrator and leaves its own folder writable by administrators only.</summary>
    private async Task UnlockSetupFolderAsync(string root, CancellationToken ct)
    {
        var folder = EaPaths.Resolve(root, SetupFolder);
        if (Directory.Exists(folder) && !_permissions.Check(folder).CanWrite) await _platform.UnlockFolderAsync(folder, ct);
    }

    private void WriteFile(PackageTransfer transfer, int index)
    {
        var job = transfer.Job;
        var relative = transfer.Files[index].Path;
        SetPhase(job, OperationPhase.Transferring);
        var temporary = EaPaths.Resolve(transfer.Root, $".crimson-ea-{job.Item.OperationId:N}-{index}.tmp");
        var created = false;
        try
        {
            using (var source = transfer.Archive.Open(transfer.Entries[index]))
            using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                EaArchive.CopyChecked(source, destination, transfer.Entries[index], job.Cancellation.Token, bytes =>
                {
                    job.CompletedBytes += bytes;
                    job.Item.TransferRates.RecordWrite(bytes);
                    Progress(job);
                }, () => Check(job));
            }
            Check(job);
            PrepareDestination(transfer.Root, relative, transfer.Replaceable, replaceConflicts: true);
            File.Move(temporary, EaPaths.Resolve(transfer.Root, relative), overwrite: true);
            transfer.Owned.Add(relative);
        }
        finally { if (created && File.Exists(temporary)) InstallPathPolicy.DeleteFile(transfer.Root, temporary); }
    }

    private Task SaveOwnershipAsync(PackageTransfer transfer, ISet<string> owned, CancellationToken ct) =>
        _store.SaveAsync(transfer.Record with { Files = WithOwnership(transfer.Tracked, owned) }, ct);

    /// <summary>Records only what was verified or written: a claimed path left unwritten could later hold a user's file.</summary>
    private async Task WithdrawUnwrittenClaimsAsync(PackageTransfer transfer)
    {
        try { await SaveOwnershipAsync(transfer, transfer.Owned, CancellationToken.None); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.Warning("EA file ownership could not be saved ({ErrorType})", error.GetType().Name);
        }
    }

    private async Task FinishPackageAsync(PackageTransfer transfer)
    {
        var job = transfer.Job;
        SetPhase(job, OperationPhase.Finalizing);
        if (!transfer.IsImport) await DeleteObsoleteFilesAsync(transfer);
        // Obsolete paths are gone, so the record lists only the current package.
        var record = transfer.Record with
        {
            Files = WithOwnership(transfer.Files, transfer.Owned),
            NeedsRepair = transfer.IsImport && transfer.DamagedFiles > 0,
            InstalledAt = DateTimeOffset.UtcNow
        };
        await _store.SaveAsync(record, job.Cancellation.Token);
        if (transfer.IsImport)
        {
            job.Item.StatusMessage = UiStrings.Format(
                transfer.DamagedFiles > 0 ? UiStrings.ImportRepairFilesFormat : UiStrings.ImportVerifiedFilesFormat,
                transfer.Files.Length, transfer.DamagedFiles);
        }
        else
        {
            await _platform.RunTouchupAsync(transfer.Archive.Manifest, record, job.Item.Action, job.Cancellation.Token);
            // Files an add-on found in place become its own only now, so cancelling its install leaves them alone.
            await _store.SaveAsync(record with { Files = transfer.Files, SetupPending = false, InstallPending = false }, CancellationToken.None);
        }
        await CreateShortcutsAsync(job.Item);
    }

    private async Task DeleteObsoleteFilesAsync(PackageTransfer transfer)
    {
        var retained = transfer.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var old in transfer.PreviousFiles.Where(file => file.IsOwned && !retained.Contains(file.Path)))
        {
            var path = EaPaths.Resolve(transfer.Root, old.Path);
            if (Directory.Exists(path)) continue;
            await UnlockSetupFolderAsync(transfer, old.Path);
            InstallPathPolicy.DeleteFile(transfer.Root, path);
        }
    }

    private static void PrepareDestination(string root, string relative, ISet<string> owned, bool replaceConflicts)
    {
        var path = EaPaths.Resolve(root, relative);
        var segments = relative.Split('/');
        for (var index = 1; index < segments.Length; index++)
        {
            var parent = string.Join('/', segments.Take(index));
            var folder = EaPaths.Resolve(root, parent);
            if (File.Exists(folder))
            {
                RequireOwned(parent, owned);
                if (replaceConflicts) InstallPathPolicy.DeleteFile(root, folder);
            }
            if (replaceConflicts) Directory.CreateDirectory(folder);
        }
        if (File.Exists(path)) RequireOwned(relative, owned);
        if (Directory.Exists(path)) ClearDirectory(root, path, owned, replaceConflicts);
    }

    /// <summary>Checks that a folder in the way of a package file holds only owned files, then removes it when asked to.</summary>
    private static void ClearDirectory(string root, string path, ISet<string> owned, bool delete)
    {
        var files = new List<string>();
        var folders = new List<string>();
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var directory))
        {
            folders.Add(directory);
            var directoryPath = EaPaths.Relative(Path.GetRelativePath(root, directory));
            if (!owned.Any(file => file.StartsWith(directoryPath + "/", StringComparison.OrdinalIgnoreCase)))
                throw FileConflict(directoryPath);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var child = EaPaths.Relative(Path.GetRelativePath(root, entry));
                EaPaths.Resolve(root, child);
                if (Directory.Exists(entry)) pending.Push(entry);
                else
                {
                    RequireOwned(child, owned);
                    files.Add(entry);
                }
            }
        }
        if (!delete) return;
        foreach (var file in files) InstallPathPolicy.DeleteFile(root, file);
        foreach (var folder in folders.OrderByDescending(folder => folder.Length))
        {
            EaPaths.Resolve(root, Path.GetRelativePath(root, folder));
            Directory.Delete(folder);
        }
    }

    private static void RequireOwned(string relative, ISet<string> owned)
    {
        if (!owned.Contains(relative)) throw FileConflict(relative);
    }
    private static EaOperationException FileConflict(string relative) =>
        new(new OperationFailure(OperationFailureKind.Storage, "ea_file_conflict",
            UiStrings.Format(UiStrings.EaFileConflictFormat, relative), UiStrings.EaResolveFileConflict, true));

    private static EaInstalledFile[] WithOwnership(IEnumerable<EaInstalledFile> files, ISet<string> owned) =>
        files.Select(file => file.IsOwned == owned.Contains(file.Path) ? file : file with { IsOwned = !file.IsOwned }).ToArray();

    private async Task VerifyAsync(Job job, EaInstalledGame installed)
    {
        if (installed.Files.Count == 0) throw new InvalidDataException("The EA installation has no recorded files.");
        SetPhase(job, OperationPhase.Verifying);
        job.Item.TotalWriteSizeBytes = installed.InstallBytes;
        job.Item.TotalWriteSizeMb = installed.InstallBytes / MiB;
        var damaged = 0;
        foreach (var file in installed.Files)
        {
            Check(job);
            if (!EaArchive.VerifyFile(EaPaths.Resolve(installed.InstallPath, file.Path), file.Size, file.Crc32,
                job.Cancellation.Token, () => Check(job))) damaged++;
            job.CompletedBytes += file.Size;
            Progress(job);
        }
        await _store.SaveAsync(installed with { NeedsRepair = damaged > 0 }, job.Cancellation.Token);
        if (damaged > 0) throw new EaOperationException(OperationFailure.Verification(damaged));
    }
    private async Task UninstallAsync(Job job, EaInstalledGame installed)
    {
        SetPhase(job, OperationPhase.Uninstalling);
        Check(job);
        var addons = AddonsIn(installed);
        // First, because newer games unregister their anti-cheat with a program from the game folder.
        if (installed.BaseOfferId is null && HasOtherContent([installed, .. addons]))
            _log.Information("EA cleanup skipped: the installation folder also holds files of something else");
        else await RunCleanupAsync(job, installed);
        foreach (var addon in addons) await RemoveInstalledAsync(addon, job.Cancellation.Token);
        await RemoveInstalledAsync(installed, job.Cancellation.Token);
        RemoveShortcuts(job.Item);
    }

    private EaInstalledGame[] AddonsIn(EaInstalledGame game) => _store.Games.Where(other => other.BaseOfferId == game.OfferId).ToArray();

    private async Task RunCleanupAsync(Job job, EaInstalledGame installed)
    {
        if (await _platform.RunCleanupAsync(installed, job.Cancellation.Token)) return;
        job.UserCancelled = true;
        throw new OperationCanceledException();
    }

    /// <summary>
    /// Whether the top level of the game's folder holds anything the game and its add-ons did not put there, which EA's cleanup would delete.
    /// </summary>
    private static bool HasOtherContent(IReadOnlyList<EaInstalledGame> gameAndAddons)
    {
        var root = EaPaths.Root(gameAndAddons[0].InstallPath);
        if (!Directory.Exists(root)) return false;
        var known = gameAndAddons.SelectMany(game => game.Files).Where(file => file.IsOwned).Select(file => EaPaths.Relative(file.Path).Split('/')[0])
            .Concat(s_setupFolders).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFileSystemEntries(root).Any(entry => !known.Contains(Path.GetFileName(entry)));
    }

    /// <summary>A cancelled first install removes the files it wrote and its record; other cancelled work stays repairable.</summary>
    private async Task RemoveCancelledInstallAsync(InstallItem item)
    {
        if (item.Action != ActionType.Install) return;
        try
        {
            var installed = _store.Find(EaLauncherProvider.NativeId(item.AppName));
            if (installed is null) RemoveIfEmpty(item.Location);
            else if (installed.InstallPending) await RemoveInstalledAsync(installed, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or EaOperationException)
        {
            // The record stays, so the remaining files can still be uninstalled.
            _log.Warning("EA cancelled-install cleanup failed ({ErrorType})", error.GetType().Name);
            ReportSecondaryFailure(item, OperationFailureClassifier.Classify(error) with
            {
                Code = "cancelled_install_cleanup_failed",
                CanRetry = false
            });
        }
    }
    private async Task RemoveInstalledAsync(EaInstalledGame installed, CancellationToken ct)
    {
        var root = EaPaths.Root(installed.InstallPath);
        var others = _store.Games.Where(game => game.OfferId != installed.OfferId).ToArray();
        var shared = others.Where(game => game.InstallPath.Equals(root, StringComparison.OrdinalIgnoreCase)).SelectMany(game => game.Files)
            .Where(file => file.IsOwned).Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        await UnlockSetupFolderAsync(root, ct);
        // Once removal starts it runs to the end: stopping between files would only leave a half-removed game.
        var removed = false;
        try
        {
            foreach (var file in installed.Files)
            {
                var path = EaPaths.Resolve(root, file.Path);
                if (!file.IsOwned || shared.Contains(file.Path) || Directory.Exists(path)) continue;
                InstallPathPolicy.DeleteFile(root, path);
                removed = true;
            }
            DeleteTemporaryFiles(root);
            InstallPathPolicy.RemoveEmptyDirectories(root, others.Select(game => game.InstallPath));
        }
        catch (Exception) when (removed && !installed.NeedsRepair)
        {
            // The record stays so uninstall can be retried; a partly removed game can only be repaired, not launched.
            await _store.SaveAsync(installed with { NeedsRepair = true }, CancellationToken.None);
            throw;
        }
        await _store.RemoveAsync(installed.OfferId, CancellationToken.None);
    }
    private void RemoveShortcuts(InstallItem item)
    {
        try
        {
            if (_findGame(item.AppName) is { } game) _shortcuts.Remove(game);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _log.Warning("EA shortcuts could not be removed ({ErrorType})", error.GetType().Name);
            ReportSecondaryFailure(item, new OperationFailure(OperationFailureKind.Storage, "shortcut_cleanup_failed",
                UiStrings.TheGameWasRemovedButItsShortcutsCouldNotBeRemoved, UiStrings.RemoveTheRemainingCrimsonShortcutsManually, false));
        }
    }
    private async Task MoveAsync(Job job, EaInstalledGame installed)
    {
        if (installed.BaseOfferId is not null) throw new InvalidDataException("An EA add-on moves with its game.");
        SetPhase(job, OperationPhase.Moving);
        var source = EaPaths.Root(installed.InstallPath);
        var destination = EaPaths.Root(job.Item.MoveLocation);
        RequireExclusiveFolder(destination, installed.OfferId);
        var alreadyMoved = destination.Equals(source, StringComparison.OrdinalIgnoreCase) && installed.SetupPending;
        if (!alreadyMoved) await RelocateAsync(job, installed, source, destination);
        var moved = _store.Find(installed.OfferId)!;
        var manifest = await ReadInstalledManifestAsync(destination, moved.ManifestPath, job.Cancellation.Token)
            ?? throw new InvalidDataException("The EA installation manifest is missing.");
        await _platform.RunTouchupAsync(manifest, moved, ActionType.Install, job.Cancellation.Token);
        await _store.SaveAsync(moved with { SetupPending = false }, CancellationToken.None);
    }
    private async Task RelocateAsync(Job job, EaInstalledGame installed, string source, string destination)
    {
        if (Directory.Exists(destination) || File.Exists(destination) || EaPaths.Overlap(source, destination))
            throw new InvalidDataException("The EA move destination must be a new, separate folder.");
        Check(job);
        var parent = Path.GetDirectoryName(destination)!;
        var parentExisted = Directory.Exists(parent);
        Directory.CreateDirectory(parent);
        RequireWritePermission(parent, removeEmptyIfFailed: !parentExisted);
        if (!_volumes.AreOnSameVolume(source, parent))
        {
            if (!parentExisted) RemoveIfEmpty(parent);
            throw new EaOperationException(new OperationFailure(OperationFailureKind.Storage, "ea_move_volume",
                UiStrings.EaMoveSameVolume, UiStrings.RetryTheOperationIfItFailsAgainReportTheProblem, false));
        }
        Directory.Move(source, destination);
        // Add-on setup needs no second run: it finds the folder through the game's registration, which the game's setup renews.
        var moved = AddonsIn(installed).Select(addon => addon with { InstallPath = destination })
            .Append(installed with { InstallPath = destination, SetupPending = true }).ToArray();
        try { await _store.SaveAsync(moved, CancellationToken.None); }
        catch { Directory.Move(destination, source); throw; }
    }

    private void RequireWritePermission(string folder, bool removeEmptyIfFailed)
    {
        var permission = _permissions.Check(folder);
        if (permission.CanWrite) return;
        _log.Warning("EA install location write check failed ({ErrorType}); cleanup result {CleanupErrorType}",
            permission.ErrorType, permission.CleanupErrorType);
        if (removeEmptyIfFailed) RemoveIfEmpty(folder);
        throw new UnauthorizedAccessException("No write permissions to install location");
    }
    private static void RemoveIfEmpty(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    /// <summary>Transfer files left by a crashed job; their names change per operation, so nothing else removes them.</summary>
    private void DeleteTemporaryFiles(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var file in Directory.EnumerateFiles(root, TemporaryPattern)) InstallPathPolicy.DeleteFile(root, file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log.Warning("EA temporary files could not be removed ({ErrorType})", error.GetType().Name);
        }
    }
    private static async Task<EaManifest?> ReadInstalledManifestAsync(string root, string manifestPath, CancellationToken ct)
    {
        var file = EaPaths.Resolve(root, manifestPath.TrimStart('/', '\\'));
        if (!File.Exists(file) || new FileInfo(file).Length > EaManifest.MaximumBytes) return null;
        return EaManifest.Parse(await File.ReadAllTextAsync(file, ct));
    }
    private static async Task RequireInstalledManifestAsync(string folder, EaOffer offer, CancellationToken ct)
    {
        if (await ReadInstalledManifestAsync(folder, offer.ManifestPath, ct) is not { } manifest || !manifest.BelongsTo(offer))
            throw new InvalidDataException("The selected folder does not contain this EA game.");
    }
    private void RequireExclusiveFolder(string root, string offerId)
    {
        root = EaPaths.Root(root);
        if (_store.Games.Any(game => game.GameOfferId != offerId && EaPaths.Overlap(root, EaPaths.Root(game.InstallPath))))
            throw new InvalidDataException("EA installation folders cannot overlap.");
    }

    private async Task CreateShortcutsAsync(InstallItem item)
    {
        if (_findGame(item.AppName) is not { } game) return;
        try
        {
            if (item.CreateDesktopShortcut) await _shortcuts.CreateAsync(game, GameShortcutLocation.Desktop);
            if (item.CreateStartMenuShortcut) await _shortcuts.CreateAsync(game, GameShortcutLocation.StartMenu);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ReportSecondaryFailure(item, OperationFailureClassifier.Classify(error));
        }
    }
    private async Task<EaArchive> OpenArchiveAsync(EaOffer offer, CancellationToken ct, Action<int>? transferred = null, Action? wait = null,
        PauseGate? pause = null)
    {
        var descriptor = await _api.GetDownloadAsync(await _auth.RequireSessionAsync(ct), offer.OfferId, ct);
        var (timeout, delay) = (CdnRequestTimeout, CdnRetryDelay);
        return await Task.Run(() => new EaArchive(new EaRangeStream(_cdn, descriptor,
            async token => await _api.GetDownloadAsync(await _auth.RequireSessionAsync(token), offer.OfferId, token), ct, transferred, wait, pause)
        { RequestTimeout = timeout, RetryDelay = delay }, offer), ct);
    }
    /// <summary>
    /// The install dialog asks for languages and then sizes per language; one short-lived listing serves them all
    /// instead of renewing the download URL and re-reading the archive directory each time.
    /// </summary>
    private async Task<ArchiveListing> GetListingAsync(EaOffer offer, CancellationToken ct)
    {
        var generation = _auth.Generation;
        lock (_sync)
        {
            if (_listing is { } cached && cached.OfferId == offer.OfferId && cached.Version == offer.Version &&
                cached.Generation == generation && Stopwatch.GetElapsedTime(cached.Created) < s_listingLifetime)
                return cached;
        }
        using var archive = await OpenArchiveAsync(offer, ct);
        var listing = new ArchiveListing(offer.OfferId, offer.Version, generation, Stopwatch.GetTimestamp(), archive.Manifest,
            archive.Zip.Entries.Select(entry => new EaArchiveEntry(entry.FullName, entry.ExternalAttributes, entry.Length, entry.CompressedLength)).ToArray());
        lock (_sync) _listing = listing;
        return listing;
    }
    public async Task<(double DownloadBytes, double InstallBytes)> GetGameDownloadInstallSizes(string appName, CancellationToken cancellationToken = default) =>
        await GetSizesForLanguages(appName, [], cancellationToken);
    public async Task<(double DownloadBytes, double InstallBytes)> GetSizesForLanguages(string appName, IReadOnlyList<string> languages, CancellationToken cancellationToken = default)
    {
        var offer = await _catalog.RequireOfferAsync(appName, cancellationToken);
        var listing = await GetListingAsync(offer, cancellationToken);
        return await Task.Run(() =>
        {
            var locale = languages.FirstOrDefault() ?? _store.Find(offer.OfferId)?.Locale ?? CultureInfo.CurrentUICulture.Name;
            var files = listing.Manifest.SelectFiles(listing.Entries, locale);
            return ((double)files.Sum(file => file.CompressedLength), (double)files.Sum(file => file.Length));
        }, cancellationToken);
    }
    public async Task<InstallLanguageChoice?> GetInstallLanguages(string appName, CancellationToken cancellationToken = default)
    {
        var offer = await _catalog.RequireOfferAsync(appName, cancellationToken);
        var manifest = (await GetListingAsync(offer, cancellationToken)).Manifest;
        if (manifest.Locales.Count == 0) return null;
        return new InstallLanguageChoice(manifest.Locales.Select(code => new InstallLanguageOption(code, EaManifest.LanguageName(code))).ToArray(),
            [manifest.ResolveLocale(_store.Find(offer.OfferId)?.Locale ?? CultureInfo.CurrentUICulture.Name)], AllowsMultiple: false);
    }
    public async Task<long?> GetInstalledSizeBytes(string appName, CancellationToken cancellationToken = default)
    {
        await _store.LoadAsync(cancellationToken);
        return _store.Find(EaLauncherProvider.NativeId(appName))?.InstallBytes;
    }
    public IReadOnlyList<LauncherGame> GetAddons(string appName)
    {
        var id = EaLauncherProvider.NativeId(appName);
        if (_catalog.Snapshot?.Offers.FirstOrDefault(offer => offer.OfferId == id && offer.IsBaseGame) is not { } game) return [];
        return EaAddons.Of(game, _catalog).Select(addon => _findGame(new GameId(EaLauncherProvider.ProviderId, addon.OfferId).ToString()))
            .OfType<LauncherGame>().ToArray();
    }
    public async Task<long?> GetAddonSizeBytes(string appName, CancellationToken cancellationToken = default)
    {
        await _store.LoadAsync(cancellationToken);
        if (_store.Find(EaLauncherProvider.NativeId(appName)) is { } installed) return installed.InstallBytes;
        try { return (long)(await GetGameDownloadInstallSizes(appName, cancellationToken)).InstallBytes; }
        catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            _log.Warning("EA add-on size is unavailable ({ErrorType})", error.GetType().Name);
            return null;
        }
    }
    public async Task<IReadOnlyList<ImportCandidate>> DiscoverImportCandidates(CancellationToken cancellationToken = default)
    {
        var catalog = await _catalog.GetAsync(ct: cancellationToken);
        await _store.LoadAsync(cancellationToken);
        var result = new List<ImportCandidate>();
        foreach (var folder in await _platform.FindInstallFoldersAsync(cancellationToken))
        {
            // Another offer of the same game, such as its trial, matches a folder that is already recorded.
            if (_store.Games.Any(game => EaPaths.Overlap(Path.TrimEndingDirectorySeparator(folder), game.InstallPath))) continue;
            // Offers almost always share one manifest path, so each folder's manifest is read and parsed once.
            var manifests = new Dictionary<string, EaManifest?>(StringComparer.OrdinalIgnoreCase);
            foreach (var offer in catalog.Offers.Where(offer => offer.IsBaseGame && !offer.IsReplaced && offer.CanInstall && _store.Find(offer.OfferId) is null))
            {
                if (!manifests.TryGetValue(offer.ManifestPath, out var manifest))
                {
                    try { manifest = await ReadInstalledManifestAsync(folder, offer.ManifestPath, cancellationToken); }
                    catch (Exception error) when (error is not OperationCanceledException) { manifest = null; }
                    manifests[offer.ManifestPath] = manifest;
                }
                if (manifest?.BelongsTo(offer) == true)
                    result.Add(new ImportCandidate(new GameId("ea", offer.OfferId).ToString(), offer.Title, folder));
            }
        }
        return result;
    }
    public async Task<OperationFailure?> ValidateImportLocation(string appName, string installPath, CancellationToken cancellationToken = default)
    {
        try
        {
            var offer = await _catalog.RequireOfferAsync(appName, cancellationToken);
            await RequireInstalledManifestAsync(installPath, offer, cancellationToken);
            return null;
        }
        catch (Exception error) when (error is not OperationCanceledException) { return OperationFailureClassifier.Classify(error); }
    }

    public void PauseInstall()
    {
        InstallItem? item;
        lock (_sync)
        {
            if (_current is not { Finished: false } job || job.Item.Status is not (ActionStatus.Processing or ActionStatus.OnGoing) ||
                job.Item.Phase is not (OperationPhase.Transferring or OperationPhase.Verifying)) return;
            job.Pause.Pause();
            job.Item.Status = ActionStatus.Paused;
            item = job.Item;
            item.TransferRates.SetTransferring(false);
            item.DownloadSpeedRawMiB = item.WriteSpeedMiB = 0;
        }
        Publish(item);
    }
    public void ResumeInstall()
    {
        InstallItem? item;
        lock (_sync)
        {
            if (_current is not { Finished: false } job || job.Item.Status != ActionStatus.Paused) return;
            job.Item.Status = ActionStatus.Processing;
            item = job.Item;
            item.TransferRates.SetTransferring(item.Phase == OperationPhase.Transferring);
            job.Pause.Resume();
        }
        Publish(item);
    }
    public void CancelInstall(string appName)
    {
        EaLauncherProvider.NativeId(appName);
        Job? cancelled = null;
        Job? cancelling = null;
        lock (_sync)
        {
            if (_current is { Finished: false } current && current.Item.AppName == appName)
            {
                if (current.UserCancelled) return;
                current.UserCancelled = true;
                current.Item.Status = ActionStatus.Cancelling;
                current.Cancellation.Cancel();
                cancelling = current;
            }
            else
            {
                foreach (var job in _queue.ToArray())
                {
                    _queue.Dequeue();
                    if (job.Item.AppName == appName) cancelled = job; else _queue.Enqueue(job);
                }
            }
        }
        if (cancelling is not null)
        {
            // Setup and finalizing may take a while to notice; show that the cancel was accepted.
            cancelling.Item.TransferRates.SetTransferring(false);
            Publish(cancelling.Item);
            return;
        }
        if (cancelled is null) return;
        Finish(cancelled.Item, ActionStatus.Cancelled);
        cancelled.Dispose();
        if (cancelled.Item.Action == ActionType.Install) CancelQueuedAddons(cancelled.Item);
    }
    public async Task StopProcessing()
    {
        Task worker;
        lock (_sync) { _stopping = true; _current?.Cancellation.Cancel(); worker = _worker; }
        await worker;
    }
    public async ValueTask DisposeAsync()
    {
        await StopProcessing();
        lock (_sync) { foreach (var job in _queue) job.Dispose(); _queue.Clear(); }
    }
    public async Task LoadPendingInstalls()
    {
        await _store.LoadAsync();
        lock (_sync)
        {
            // Without an account the operation stays on disk; this runs again after the sign-in.
            if (_pendingLoaded || _auth.Session is null) return;
            _pendingLoaded = true;
        }
        if (!File.Exists(PendingPath)) return;
        try
        {
            var pending = JsonSerializer.Deserialize(await File.ReadAllTextAsync(PendingPath), EaJsonContext.Default.PendingOperation);
            if (pending is null || pending.Owner != _auth.Session?.Identity.UserId) return;
            Enqueue(pending.ToItem(), paused: true);
        }
        catch (Exception error) when (error is JsonException or IOException or ArgumentException)
        {
            _log.Warning("EA pending operation could not be restored ({ErrorType})", error.GetType().Name);
        }
    }
    public bool RetryFailedOperation(string appName)
    {
        InstallItem? failed;
        lock (_sync) failed = _history.FirstOrDefault(item => item.AppName == appName);
        return failed?.Status == ActionStatus.Failed && failed.Failure?.CanRetry == true && TryAddToQueue(new InstallItem(appName, failed.Action, failed.Location)
        {
            MoveLocation = failed.MoveLocation,
            Languages = failed.Languages,
            CreateDesktopShortcut = failed.CreateDesktopShortcut,
            CreateStartMenuShortcut = failed.CreateStartMenuShortcut
        });
    }
    public void ReportPreparationFailure(string appName, ActionType action, Exception exception) => ReportPreparationFailure(appName, action, OperationFailureClassifier.Classify(exception));
    public void ReportPreparationFailure(string appName, ActionType action, OperationFailure failure)
    {
        EaLauncherProvider.NativeId(appName);
        Notify(OperationError, OperationSnapshot.From(new InstallItem(appName, action, "")
        { Status = ActionStatus.Failed, Phase = OperationPhase.Preparing, Failure = failure }));
    }
    public void ReportSecondaryFailure(InstallItem install, OperationFailure failure)
    {
        install.Notice = failure;
        Notify(OperationError, OperationSnapshot.From(install) with { Failure = failure });
        Publish(install);
    }
    private static OperationFailure GameRunningFailure() => new(OperationFailureKind.Unknown, "ea_game_running",
        UiStrings.EaGameRunning, UiStrings.EaCloseGameAndRetry, true);
    private static OperationFailure AccountChangedFailure() => new(OperationFailureKind.Unknown, "ea_account_changed",
        UiStrings.TheOperationStoppedUnexpectedly, UiStrings.Format(UiStrings.SignInToStoreFormat, "EA"), true);
    private void Check(Job job)
    {
        job.Pause.WaitAsync(job.Cancellation.Token).GetAwaiter().GetResult();
        job.Cancellation.Token.ThrowIfCancellationRequested();
        if (_auth.Generation != job.Generation || _auth.Session?.Identity.UserId != job.Owner)
        {
            job.AccountChanged = true;
            throw new EaOperationException(AccountChangedFailure());
        }
    }
    private void SetPhase(Job job, OperationPhase phase)
    {
        lock (_sync)
        {
            if (job.Item.Phase == phase) return;
            job.Item.Phase = phase;
            if (phase == OperationPhase.Finalizing) job.Pause.Resume();
            if (!job.UserCancelled) job.Item.Status = job.Pause.IsPaused ? ActionStatus.Paused : ActionStatus.Processing;
            job.Item.TransferRates.SetTransferring(phase == OperationPhase.Transferring && !job.Pause.IsPaused && !job.UserCancelled);
        }
        Publish(job.Item);
    }
    /// <summary>Called from every connection as its bytes arrive.</summary>
    private void RecordDownload(InstallItem item, int bytes)
    {
        item.TransferRates.RecordDownload(bytes);
        lock (_sync) item.DownloadedSizeMiB += bytes / MiB;
    }
    private void SampleRates(InstallItem item)
    {
        lock (_sync)
        {
            if (item.TransferRates.Sample() is not { } sample) return;
            item.DownloadSpeedRawMiB = sample.DownloadMiBPerSecond;
            item.WriteSpeedMiB = sample.WriteMiBPerSecond;
        }
        Notify(TransferRatesUpdated, OperationSnapshot.From(item));
    }
    private void Progress(Job job)
    {
        if (job.Clock.Elapsed - job.LastProgress < TimeSpan.FromMilliseconds(250)) return;
        job.LastProgress = job.Clock.Elapsed;
        var item = job.Item;
        item.WrittenSizeMiB = job.CompletedBytes / MiB;
        item.ProgressPercentage = item.TotalWriteSizeBytes > 0 ? (int)Math.Clamp(job.CompletedBytes * 100d / item.TotalWriteSizeBytes, 0, 100) : 0;
        Publish(item);
    }
    private void Finish(Job job, ActionStatus status) => Finish(job.Item, status, job);
    private void Finish(InstallItem item, ActionStatus status, Job? job = null)
    {
        item.TransferRates.SetTransferring(false);
        item.DownloadSpeedRawMiB = item.WriteSpeedMiB = 0;
        if (status == ActionStatus.Success) { item.ProgressPercentage = 100; item.WrittenSizeMiB = item.TotalWriteSizeMb; }
        lock (_sync)
        {
            // Pause and cancel check Finished under the same lock, so they can no longer rewrite a terminal status.
            if (job is not null) job.Finished = true;
            item.Status = status;
            _history.RemoveAll(old => old.AppName == item.AppName);
            _history.Insert(0, item);
            if (_history.Count > 50) _history.RemoveAt(50);
        }
        Publish(item);
        if (status == ActionStatus.Failed) Notify(OperationError, OperationSnapshot.From(item) with { ShowErrorDialog = true });
    }
    private void Publish(InstallItem item)
    {
        Notify(InstallationStatusChanged, item);
        Notify(InstallProgressUpdate, item);
        Notify(OperationUpdated, OperationSnapshot.From(item));
    }
    private void Notify<T>(Action<T>? observers, T value)
    {
        if (observers is null) return;
        foreach (Action<T> observer in observers.GetInvocationList())
        {
            try { observer(value); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _log.Warning("EA installation observer failed ({ErrorType})", error.GetType().Name);
            }
        }
    }
    internal sealed record PendingOperation(string Owner, string AppName, ActionType Action, string Location,
        string? MoveLocation, IReadOnlyList<string>? Languages, bool DesktopShortcut, bool StartMenuShortcut)
    {
        internal static PendingOperation From(Job job) => new(job.Owner, job.Item.AppName, job.Item.Action,
            job.Item.Location, job.Item.MoveLocation, job.Item.Languages, job.Item.CreateDesktopShortcut, job.Item.CreateStartMenuShortcut);
        internal InstallItem ToItem() => new(AppName, Action, Location)
        { MoveLocation = MoveLocation!, Languages = Languages, CreateDesktopShortcut = DesktopShortcut, CreateStartMenuShortcut = StartMenuShortcut };
    }
    internal sealed class Job : IDisposable
    {
        public Job(InstallItem item, string owner, int generation, bool paused)
        {
            Item = item;
            Owner = owner;
            Generation = generation;
            if (paused) Pause.Pause();
        }
        public InstallItem Item { get; }
        public string Owner { get; }
        public int Generation { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public PauseGate Pause { get; } = new();
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public TimeSpan LastProgress { get; set; }
        public long CompletedBytes { get; set; }
        /// <summary>Set under the manager lock once the terminal status is written.</summary>
        public bool Finished { get; set; }
        /// <summary>Only a user's cancel ends the job as Cancelled.</summary>
        public bool UserCancelled { get; set; }
        public bool AccountChanged { get; set; }
        public void Dispose() => Cancellation.Dispose();
    }
    /// <summary>One package operation: the files it compares or writes, and the ownership established so far.</summary>
    private sealed class PackageTransfer(Job job, EaArchive archive, IReadOnlyList<EaInstalledFile> previousFiles)
    {
        public Job Job { get; } = job;
        public EaArchive Archive { get; } = archive;
        public IReadOnlyList<EaInstalledFile> PreviousFiles { get; } = previousFiles;
        /// <summary>The package entries; <see cref="Files"/> describes the same files in the same order.</summary>
        public required IReadOnlyList<ZipArchiveEntry> Entries { get; init; }
        public required EaInstalledFile[] Files { get; init; }
        /// <summary>Package files plus files only the previous version had.</summary>
        public required EaInstalledFile[] Tracked { get; init; }
        public required HashSet<string> Owned { get; init; }
        /// <summary>Paths whose files this job may overwrite or remove to make room for the package.</summary>
        public required HashSet<string> Replaceable { get; init; }
        public required EaInstalledGame Record { get; init; }
        public int DamagedFiles { get; set; }
        public bool SetupFolderUnlocked { get; set; }
        public bool IsImport => Job.Item.Action == ActionType.Import;
        public string Root => Record.InstallPath;
    }
    private sealed record ArchiveListing(string OfferId, string Version, int Generation, long Created, EaManifest Manifest,
        IReadOnlyList<EaArchiveEntry> Entries);
}
