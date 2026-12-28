using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Models;
using Serilog;

namespace Crimson.Providers.Ea;

/// <summary>The cloud state this computer last matched, and the files it consisted of.</summary>
internal sealed record EaCloudSaveState(string SnapshotId, IReadOnlyList<string> Names);

/// <summary>
/// Keeps a game's saves in step with EA's cloud: downloads before launch, uploads after exit. EA treats all saves of a game as one
/// state, so a sync goes one way for all of them, and only a state both sides changed needs the user. Local files are never
/// replaced or removed without a backup.
/// </summary>
public sealed class EaCloudSaves : ICloudSaveConflictSource
{
    internal const int MaximumBackupsPerGame = 5;
    private readonly string _root;
    private readonly EaCloudSync _cloud;
    private readonly ILogger _log;
    private readonly Func<string?, IReadOnlyDictionary<string, string>> _folders;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, CloudSaveSyncStatus> _status = new(StringComparer.Ordinal);

    public EaCloudSaves(string providerRoot, EaCloudSync cloud, ILogger log)
        : this(providerRoot, cloud, log, EaCloudSaveRules.Folders, () => DateTimeOffset.UtcNow) { }

    internal EaCloudSaves(string providerRoot, EaCloudSync cloud, ILogger log,
        Func<string?, IReadOnlyDictionary<string, string>> folders, Func<DateTimeOffset> clock)
    {
        _root = Path.GetFullPath(providerRoot);
        _cloud = cloud;
        _log = log;
        _folders = folders;
        _clock = clock;
    }

    public event Action<string, CloudSaveSyncStatus>? SyncStatusChanged;
    public Func<CloudSaveConflict, Task<CloudSaveResolution>>? ConflictResolver { get; set; }
    public CloudSaveSyncStatus GetSyncStatus(string appName) => _status.GetValueOrDefault(appName, CloudSaveSyncStatus.Idle);

    /// <param name="installPath">Null while the game is not installed; saves kept inside its folder then do not count.</param>
    public bool Supports(EaOffer offer, string? installPath) => Rules(offer, installPath) is not null;

    /// <summary>Never throws, except when the launch it belongs to is cancelled.</summary>
    public async Task SyncBeforeLaunchAsync(EaSession session, EaOffer offer, EaInstalledGame installed, CancellationToken ct)
    {
        await RunAsync(session, offer, installed, afterExit: false, ct);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>Never throws.</summary>
    public Task SyncAfterExitAsync(EaSession session, EaOffer offer, EaInstalledGame installed) =>
        RunAsync(session, offer, installed, afterExit: true, CancellationToken.None);

    private async Task RunAsync(EaSession session, EaOffer offer, EaInstalledGame installed, bool afterExit, CancellationToken ct)
    {
        if (Rules(offer, installed.InstallPath) is not { } rules) return;
        await _gate.WaitAsync(ct);
        try { await SyncAsync(new Job(session, offer, rules), afterExit, ct); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Sync problems never block playing; the saved state is unchanged, so the next sync compares again.
            _log.Warning("EA cloud save sync {Stage} failed for {Offer}: {ErrorType}",
                afterExit ? "after exit" : "before launch", offer.OfferId, error.GetType().Name);
        }
        finally
        {
            SetStatus(AppName(offer), CloudSaveSyncStatus.Idle);
            _gate.Release();
        }
    }

    private EaCloudSaveRules? Rules(EaOffer offer, string? installPath) =>
        offer.CloudSaveCriteria.Length == 0 || offer.MasterTitleId.Length == 0
            ? null : EaCloudSaveRules.Parse(offer.CloudSaveCriteria, _folders(installPath));

    private async Task SyncAsync(Job job, bool afterExit, CancellationToken ct)
    {
        SetStatus(job.AppName, CloudSaveSyncStatus.Checking);
        var local = await ReadLocalAsync(job.Rules, ct);
        var remote = await _cloud.WithLockAsync(job.Session, job.CloudId, write: false, held => _cloud.GetManifestAsync(held, ct), ct);
        var state = await LoadStateAsync(job, ct);
        var direction = Compare(local, remote, state);
        if (direction == Direction.Conflict) direction = await ResolveAsync(job, local, remote);
        switch (direction)
        {
            case Direction.None:
                await SaveStateAsync(job, remote, ct);
                break;
            case Direction.Download when afterExit && local.Files.Count == 0:
                // The saves were just deleted in the game. They are only restored before the next launch, as with Ubisoft.
                break;
            case Direction.Download:
                SetStatus(job.AppName, CloudSaveSyncStatus.Downloading);
                await DownloadAsync(job, remote, state, ct);
                break;
            case Direction.Upload when afterExit:
                SetStatus(job.AppName, CloudSaveSyncStatus.Uploading);
                await UploadAsync(job, local, remote, ct);
                break;
            case Direction.Upload:
                // The game is about to change these saves again; acknowledging the cloud state makes the upload after exit unambiguous.
                await SaveStateAsync(job, remote, ct);
                break;
        }
    }

    private static Direction Compare(EaCloudManifest local, EaCloudManifest remote, EaCloudSaveState? state)
    {
        if (remote.Files.Count == 0) return local.Files.Count == 0 ? Direction.None : Direction.Upload;
        if (local.Files.Count == 0) return Direction.Download;
        if (local.SnapshotId == remote.SnapshotId) return Direction.None;
        if (state?.SnapshotId == remote.SnapshotId) return Direction.Upload;
        // Unchanged since the last sync here, or a state the cloud has already moved on from.
        if (state?.SnapshotId == local.SnapshotId || remote.Snapshots.Contains(local.SnapshotId)) return Direction.Download;
        return Direction.Conflict;
    }

    private async Task<Direction> ResolveAsync(Job job, EaCloudManifest local, EaCloudManifest remote)
    {
        if (ConflictResolver is not { } resolver) return Direction.Skip;
        var resolution = await resolver(new CloudSaveConflict(job.AppName, LastModified(local), LastModified(remote),
            local.Files.Sum(TotalSize), remote.Files.Sum(TotalSize)));
        return resolution switch
        {
            CloudSaveResolution.KeepLocal => Direction.Upload,
            CloudSaveResolution.KeepCloud => Direction.Download,
            _ => Direction.Skip
        };
    }
    private static DateTimeOffset LastModified(EaCloudManifest manifest) =>
        manifest.Files.SelectMany(file => file.Names).Max(name => name.Modified);
    private static long TotalSize(EaCloudFile file) => file.Size * file.Names.Count;

    private static async Task<EaCloudManifest> ReadLocalAsync(EaCloudSaveRules rules, CancellationToken ct)
    {
        var files = new List<(string Md5, long Size, EaCloudName Name)>();
        foreach (var path in rules.FindFiles())
        {
            var info = new FileInfo(path);
            await using var stream = info.OpenRead();
            if (stream.Length > EaCloudSync.MaximumFileBytes) throw new InvalidDataException("A save file is too large for EA's cloud.");
            files.Add((Convert.ToHexStringLower(await MD5.HashDataAsync(stream, ct)), stream.Length,
                new EaCloudName(rules.ToPortable(path), info.CreationTimeUtc, info.LastWriteTimeUtc)));
        }
        return new EaCloudManifest(files.GroupBy(file => (file.Md5, file.Size))
            .Select(group => new EaCloudFile(group.Key.Md5, group.Key.Size, group.Select(file => file.Name).ToArray())).ToArray(), []);
    }

    private async Task DownloadAsync(Job job, EaCloudManifest remote, EaCloudSaveState? state, CancellationToken ct)
    {
        // Resolved before anything is fetched: one bad name in the manifest leaves every local file alone.
        var targets = remote.Files.SelectMany(file => file.Names.Select(name => (File: file, Name: name, Path: job.Rules.ToLocal(name.Name)))).ToArray();
        if (targets.DistinctBy(target => target.Path, StringComparer.OrdinalIgnoreCase).Count() != targets.Length)
            throw new InvalidDataException("An EA cloud save names the same local file twice.");
        var staged = new List<(string Temporary, string Path, DateTimeOffset Modified)>();
        try
        {
            await _cloud.WithLockAsync(job.Session, job.CloudId, write: false, async held =>
            {
                foreach (var group in targets.GroupBy(target => target.File))
                {
                    var bytes = await _cloud.DownloadAsync(held, group.Key, ct);
                    foreach (var target in group)
                    {
                        var temporary = target.Path + EaCloudSaveRules.TemporaryExtension;
                        Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!);
                        staged.Add((temporary, target.Path, target.Name.Modified));
                        await File.WriteAllBytesAsync(temporary, bytes, ct);
                    }
                }
                return true;
            }, ct);
            var backup = BackupFolder(job);
            foreach (var (temporary, path, modified) in staged)
            {
                Backup(job, backup, path);
                File.Move(temporary, path, overwrite: true);
                if (modified > DateTimeOffset.MinValue) File.SetLastWriteTimeUtc(path, modified.UtcDateTime);
            }
            RemoveObsolete(job, backup, state, targets.Select(target => target.Path));
        }
        finally
        {
            foreach (var (temporary, _, _) in staged) EaFile.TryDelete(temporary);
        }
        PruneBackups(job);
        await SaveStateAsync(job, remote, CancellationToken.None);
        _log.Information("EA cloud save: restored {Count} file(s) of {Offer}", targets.Length, job.Offer.OfferId);
    }

    /// <summary>Removes files an earlier sync had matched and the cloud has dropped since. Other local files stay.</summary>
    private void RemoveObsolete(Job job, string backup, EaCloudSaveState? state, IEnumerable<string> current)
    {
        var kept = current.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in state?.Names ?? [])
        {
            try
            {
                var path = job.Rules.ToLocal(name);
                if (kept.Contains(path) || !File.Exists(path)) continue;
                Backup(job, backup, path);
                File.Delete(path);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                // The downloaded saves are already in place, so a file that has to stay must not fail the sync.
                _log.Warning("EA cloud save: could not remove an obsolete file of {Offer} ({ErrorType})", job.Offer.OfferId, error.GetType().Name);
            }
        }
    }

    private async Task UploadAsync(Job job, EaCloudManifest local, EaCloudManifest expected, CancellationToken ct)
    {
        await _cloud.WithLockAsync(job.Session, job.CloudId, write: true, async held =>
        {
            var remote = await _cloud.GetManifestAsync(held, ct);
            if (remote.SnapshotId != expected.SnapshotId) throw new InvalidDataException("The EA cloud save changed during the sync.");
            var stored = remote.Files.Select(file => file.Href).ToHashSet(StringComparer.Ordinal);
            foreach (var file in local.Files.Where(file => !stored.Contains(file.Href)))
                await _cloud.UploadAsync(held, file, await ReadUnchangedAsync(job.Rules, file, ct), ct);
            // EA's own client tells a newer state from a conflict by this history.
            await _cloud.PublishAsync(held, local with { Snapshots = [.. remote.Snapshots, local.SnapshotId] }, ct);
            return true;
        }, ct);
        await SaveStateAsync(job, local, CancellationToken.None);
        _log.Information("EA cloud save: uploaded {Count} file(s) of {Offer}", local.Files.Count, job.Offer.OfferId);
    }

    private static async Task<byte[]> ReadUnchangedAsync(EaCloudSaveRules rules, EaCloudFile file, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(rules.ToLocal(file.Names[0].Name), ct);
        return Convert.ToHexStringLower(MD5.HashData(bytes)) == file.Md5
            ? bytes : throw new InvalidDataException("A save file changed during the sync.");
    }

    internal string BackupRoot(EaSession session, EaOffer offer) => Path.Combine(_root, "savegames-backup", UserKey(session), OfferKey(offer));
    private string BackupFolder(Job job) => Path.Combine(BackupRoot(job.Session, job.Offer),
        _clock().UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture));
    private static void Backup(Job job, string folder, string path)
    {
        if (!File.Exists(path)) return;
        var target = Path.Combine(folder, job.Rules.ToPortable(path).Replace("%", "").Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(path, target, overwrite: true);
    }
    private void PruneBackups(Job job)
    {
        try
        {
            var root = BackupRoot(job.Session, job.Offer);
            if (!Directory.Exists(root)) return;
            foreach (var obsolete in Directory.GetDirectories(root).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(MaximumBackupsPerGame))
                Directory.Delete(obsolete, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.Warning("EA cloud save: could not prune old backups of {Offer} ({ErrorType})", job.Offer.OfferId, error.GetType().Name);
        }
    }

    private string StatePath(Job job) => Path.Combine(_root, "cloudsaves", UserKey(job.Session), OfferKey(job.Offer) + ".json");
    private async Task<EaCloudSaveState?> LoadStateAsync(Job job, CancellationToken ct)
    {
        var path = StatePath(job);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(await File.ReadAllTextAsync(path, ct), EaJsonContext.Default.EaCloudSaveState); }
        catch (JsonException) { return null; }
    }
    private Task SaveStateAsync(Job job, EaCloudManifest manifest, CancellationToken ct) => EaFile.WriteAtomicAsync(StatePath(job),
        JsonSerializer.Serialize(new EaCloudSaveState(manifest.SnapshotId,
            manifest.Files.SelectMany(file => file.Names).Select(name => name.Name).ToArray()), EaJsonContext.Default.EaCloudSaveState), ct);

    private void SetStatus(string appName, CloudSaveSyncStatus status)
    {
        if (GetSyncStatus(appName) == status) return;
        if (status == CloudSaveSyncStatus.Idle) _status.TryRemove(appName, out _);
        else _status[appName] = status;
        try { SyncStatusChanged?.Invoke(appName, status); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // A throwing observer must not break the sync.
            _log.Warning("EA: a cloud save status observer failed ({ErrorType})", error.GetType().Name);
        }
    }

    // Account and offer IDs are opaque server values, never used unchecked as path components.
    private static string UserKey(EaSession session) =>
        ProviderDataPaths.GameFileKey(new GameId(EaLauncherProvider.ProviderId, session.Identity.UserId));
    private static string OfferKey(EaOffer offer) =>
        ProviderDataPaths.GameFileKey(new GameId(EaLauncherProvider.ProviderId, offer.OfferId));
    private static string AppName(EaOffer offer) => new GameId(EaLauncherProvider.ProviderId, offer.OfferId).ToString();

    private enum Direction { None, Download, Upload, Conflict, Skip }
    private sealed record Job(EaSession Session, EaOffer Offer, EaCloudSaveRules Rules)
    {
        public string AppName { get; } = EaCloudSaves.AppName(Offer);
        public string CloudId { get; } = Offer.MasterTitleId + "_" + Offer.MultiplayerId;
    }
}
