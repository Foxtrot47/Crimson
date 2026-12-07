using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Serilog;

namespace Crimson.Utils
{
    public class Storage : IApplicationStorage
    {
        private readonly string AppDataPath;
        private readonly string DefaultInstallDirectory;
        private readonly string UserDataFile;
        private readonly string GameAssetsFile;
        private readonly string LibraryCacheFile;
        // Marks library-cache.json as expired without rewriting it.
        private readonly string LibraryCacheStaleFile;
        private readonly string StoreDetailsCacheFile;
        private readonly string MetaDataDirectory;
        private readonly string SettingsDataFile;
        private readonly string InstallationStateFile;
        private readonly string LocalAppStateFile;
        private readonly string ManifestPath;

        internal object AccountDataLock { get; } = new();
        internal int AccountGeneration { get; private set; }

        private Dictionary<string, Game> _gameMetaDataDictionary = new();
        private Dictionary<string, LocalAppState> _localAppStateDictionary = new();
        private ILogger _logger;
        private readonly IFileSystemVolumeResolver _volumeResolver;

        public Dictionary<string, Game> GameMetaDataDictionary => _gameMetaDataDictionary;
        public Dictionary<string, LocalAppState> LocalAppStateDictionary => _localAppStateDictionary;

        public string DefaultInstallPath => DefaultInstallDirectory;
        public string AppDataDirectory => AppDataPath;

        public Storage(
            ILogger logger,
            string appDataPath,
            string defaultInstallPath,
            IFileSystemVolumeResolver? volumeResolver = null)
        {
            ArgumentNullException.ThrowIfNull(logger);
            ArgumentException.ThrowIfNullOrWhiteSpace(appDataPath);
            ArgumentException.ThrowIfNullOrWhiteSpace(defaultInstallPath);

            _logger = logger;
            _volumeResolver = volumeResolver ?? new FileSystemVolumeResolver();
            AppDataPath = Path.GetFullPath(appDataPath);
            DefaultInstallDirectory = Path.GetFullPath(defaultInstallPath);
            UserDataFile = ResolveAppDataPath("user.json");
            GameAssetsFile = ResolveAppDataPath("assets.json");
            LibraryCacheFile = ResolveAppDataPath("library-cache.json");
            LibraryCacheStaleFile = ResolveAppDataPath("library-cache.stale");
            StoreDetailsCacheFile = ResolveAppDataPath("store-details.json");
            MetaDataDirectory = ResolveAppDataPath("metadata");
            SettingsDataFile = ResolveAppDataPath("settings.json");
            InstallationStateFile = ResolveAppDataPath("install_state.json");
            LocalAppStateFile = ResolveAppDataPath("localstate.json");
            ManifestPath = ResolveAppDataPath("manifests");

            InitializeStorage();
        }

        private void InitializeStorage()
        {
            try
            {
                Directory.CreateDirectory(MetaDataDirectory);
                Directory.CreateDirectory(ManifestPath);
                // Pre-split installs stored account-bound playtime alongside public Store details.
                var legacyGameInfoCache = ResolveAppDataPath("game-info-cache.json");
                if (File.Exists(legacyGameInfoCache)) File.Delete(legacyGameInfoCache);
                _gameMetaDataDictionary = LoadMetadata();
                _localAppStateDictionary = LoadLocalAppStates();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to initialize storage");
            }
        }

        private Dictionary<string, Game> LoadMetadata()
        {
            var metadata = new Dictionary<string, Game>();
            Parallel.ForEach(
                Directory.EnumerateFiles(MetaDataDirectory, "*.json"),
                new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                file =>
                {
                    try
                    {
                        var json = File.ReadAllText(file);
                        var game = JsonSerializer.Deserialize(json, CrimsonJsonContext.Default.Game);
                        if (game is null)
                            throw new InvalidDataException("Metadata file did not contain a game record.");

                        lock (metadata)
                        {
                            metadata.Add(game.AppName, game);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "Error processing metadata file {File}", file);
                    }
                });
            return metadata;
        }

        private Dictionary<string, LocalAppState> LoadLocalAppStates()
        {
            if (!File.Exists(LocalAppStateFile))
                return [];

            var json = File.ReadAllText(LocalAppStateFile);
            if (string.IsNullOrEmpty(json))
                return [];

            return JsonSerializer.Deserialize(json, CrimsonJsonContext.Default.DictionaryStringLocalAppState) ?? [];
        }

        public Task<UserData> GetUserData()
        {
            lock (AccountDataLock)
            {
                if (!File.Exists(UserDataFile))
                    return Task.FromResult<UserData>(null);

                var jsonString = File.ReadAllText(UserDataFile);
                return Task.FromResult(JsonSerializer.Deserialize(jsonString, CrimsonJsonContext.Default.UserData));
            }
        }

        public Task SaveUserData(UserData data)
        {
            lock (AccountDataLock)
            {
                var previous = GetUserData().GetAwaiter().GetResult();
                if (previous?.AccountId is { Length: > 0 } account && account != data.AccountId)
                    ClearAccountData();
                File.WriteAllText(UserDataFile, JsonSerializer.Serialize(data, CrimsonJsonContext.Default.UserData));
            }
            return Task.CompletedTask;
        }

        public Task ClearUserData()
        {
            lock (AccountDataLock)
            {
                ClearAccountData();
            }
            return Task.CompletedTask;
        }

        private void ClearAccountData()
        {
            AccountGeneration++;
            File.Delete(UserDataFile);
            File.Delete(GameAssetsFile);
            File.Delete(LibraryCacheFile);
            File.Delete(LibraryCacheStaleFile);
            if (Directory.Exists(MetaDataDirectory))
                Directory.Delete(MetaDataDirectory, true);
            Directory.CreateDirectory(MetaDataDirectory);
            _gameMetaDataDictionary.Clear();
        }

        internal LibraryCacheSnapshot? ReadLibraryCache()
        {
            lock (AccountDataLock)
            {
                try
                {
                    var account = GetUserData().GetAwaiter().GetResult()?.AccountId;
                    if (string.IsNullOrEmpty(account)) return null;
                    return File.Exists(LibraryCacheFile)
                        ? ReadAccountLibraryCache(account)
                        : ReadLegacyLibraryCache(account);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to read library cache");
                    return null;
                }
            }
        }

        private LibraryCacheSnapshot? ReadAccountLibraryCache(string account)
        {
            var snapshot = JsonSerializer.Deserialize(File.ReadAllText(LibraryCacheFile), CrimsonJsonContext.Default.LibraryCacheSnapshot);
            if (snapshot is null) return null;
            if (File.Exists(LibraryCacheStaleFile))
                snapshot = snapshot with { UpdatedAt = DateTimeOffset.MinValue };
            return IsUsableLibraryCache(snapshot, account) ? snapshot : null;
        }

        // Existing installs have assets.json and metadata, but predate the account-bound cache file.
        private LibraryCacheSnapshot? ReadLegacyLibraryCache(string account)
        {
            if (!File.Exists(GameAssetsFile)) return null;
            var legacyAssets = JsonSerializer.Deserialize(File.ReadAllText(GameAssetsFile), CrimsonJsonContext.Default.ListAsset);
            return IsValidLibraryAssets(legacyAssets)
                ? new LibraryCacheSnapshot(account, DateTimeOffset.MinValue, legacyAssets!)
                : null;
        }

        private static bool IsUsableLibraryCache(LibraryCacheSnapshot snapshot, string account) =>
            snapshot.AccountId == account &&
            IsValidLibraryAssets(snapshot.Assets) &&
            snapshot.UpdatedAt <= DateTimeOffset.UtcNow;

        private static bool IsValidLibraryAssets(List<Asset>? assets) => assets is not null &&
            assets.All(asset => asset is not null &&
                !string.IsNullOrWhiteSpace(asset.AppName) &&
                !string.IsNullOrWhiteSpace(asset.Namespace) &&
                !string.IsNullOrWhiteSpace(asset.CatalogItemId) && asset.BuildVersion is not null);

        internal void InvalidateLibraryCache()
        {
            lock (AccountDataLock)
            {
                try
                {
                    File.WriteAllBytes(LibraryCacheStaleFile, []);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to mark library cache as stale");
                }
            }
        }

        internal void SaveLibraryCache(List<Asset> assets, DateTimeOffset updatedAt)
        {
            lock (AccountDataLock)
            {
                var temporary = LibraryCacheFile + ".tmp";
                try
                {
                    var account = GetUserData().GetAwaiter().GetResult()?.AccountId;
                    if (string.IsNullOrEmpty(account)) return;
                    var snapshot = new LibraryCacheSnapshot(account, updatedAt, assets);
                    File.WriteAllText(temporary, JsonSerializer.Serialize(snapshot, CrimsonJsonContext.Default.LibraryCacheSnapshot));
                    File.Move(temporary, LibraryCacheFile, overwrite: true);
                    // The new snapshot carries its own timestamp, so an older stale marker no longer applies.
                    File.Delete(LibraryCacheStaleFile);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to save library cache");
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
        }

        internal (StoreProductDetails Details, DateTimeOffset SavedAt)? ReadStoreProductDetailsCache(string nameSpace)
        {
            lock (AccountDataLock)
            {
                var cache = ReadStoreDetailsCache();
                return cache.StoreDetails.TryGetValue(nameSpace, out var entry) &&
                    entry?.Details is not null && entry.SavedAt <= DateTimeOffset.UtcNow
                    ? (entry.Details, entry.SavedAt)
                    : null;
            }
        }

        internal void SaveStoreProductDetailsCache(string nameSpace, StoreProductDetails details, DateTimeOffset savedAt)
        {
            lock (AccountDataLock)
            {
                var cache = ReadStoreDetailsCache();
                cache.StoreDetails[nameSpace] = new StoreProductDetailsCacheRecord(details, savedAt);
                TrimCache(cache.StoreDetails, 256, entry => entry.SavedAt);
                SaveStoreDetailsCache(cache);
            }
        }

        private StoreDetailsCacheSnapshot ReadStoreDetailsCache()
        {
            try
            {
                if (!File.Exists(StoreDetailsCacheFile))
                    return new StoreDetailsCacheSnapshot();

                var cache = JsonSerializer.Deserialize(File.ReadAllText(StoreDetailsCacheFile), CrimsonJsonContext.Default.StoreDetailsCacheSnapshot);
                if (cache is null) return new StoreDetailsCacheSnapshot();
                cache.StoreDetails ??= new Dictionary<string, StoreProductDetailsCacheRecord>(StringComparer.Ordinal);
                return cache;
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to read Store details cache");
                return new StoreDetailsCacheSnapshot();
            }
        }

        private void SaveStoreDetailsCache(StoreDetailsCacheSnapshot cache)
        {
            var temporary = StoreDetailsCacheFile + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(cache, CrimsonJsonContext.Default.StoreDetailsCacheSnapshot));
                File.Move(temporary, StoreDetailsCacheFile, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "Failed to save Store details cache");
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private static void TrimCache<T>(Dictionary<string, T> entries, int limit, Func<T, DateTimeOffset> getSavedAt)
        {
            foreach (var key in entries.OrderBy(pair => getSavedAt(pair.Value))
                         .Take(Math.Max(0, entries.Count - limit))
                         .Select(pair => pair.Key).ToList())
                entries.Remove(key);
        }

        internal void ClearStoreDetailsCache()
        {
            lock (AccountDataLock)
            {
                try
                {
                    File.Delete(StoreDetailsCacheFile);
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "Failed to clear Store details cache");
                    throw;
                }
            }
        }

        /// <summary>
        /// Sizes of app data caches; installed games and user settings are excluded. Sizes are
        /// approximate, so no lock is held while walking the manifest and metadata folders.
        /// </summary>
        public CacheUsage GetCacheUsage() => new(
            GetDirectorySize(ManifestPath),
            GetDirectorySize(MetaDataDirectory),
            GetFileSize(StoreDetailsCacheFile),
            GetFileSize(LibraryCacheFile) + GetFileSize(GameAssetsFile));

        private static long GetFileSize(string path)
        {
            try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
        }

        private static long GetDirectorySize(string path)
        {
            try
            {
                return Directory.Exists(path)
                    ? new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length)
                    : 0;
            }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
        }

        public async Task<IEnumerable<Asset>> GetGameAssetsData()
        {
            try
            {
                if (!File.Exists(GameAssetsFile))
                {
                    await SaveGameAssetsData(null);
                    return null;
                }

                await using var fileStream = File.Open(GameAssetsFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var streamReader = new StreamReader(fileStream);
                var jsonString = await streamReader.ReadToEndAsync();
                streamReader.Close();
                return JsonSerializer.Deserialize(jsonString, CrimsonJsonContext.Default.IEnumerableAsset);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to load game assets");
                return null;
            }
        }

        public Task SaveGameAssetsData(IEnumerable<Asset> data)
        {
            SaveGameAssets(data);
            return Task.CompletedTask;
        }

        internal void SaveGameAssets(IEnumerable<Asset> data)
        {
            lock (AccountDataLock)
            {
                try
                {
                    File.WriteAllText(GameAssetsFile, JsonSerializer.Serialize(data, CrimsonJsonContext.Default.IEnumerableAsset));
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Failed to save game assets");
                }
            }
        }

        public Game GetGameMetaData(string gameName)
        {
            if (!_gameMetaDataDictionary.TryGetValue(gameName, out var game)) return null;
            HydrateLocalAppState(game);
            return game;
        }

        /// <summary>
        /// Hydrate Game.LocalAppState from the authoritative LocalAppStateDictionary.
        /// </summary>
        private void HydrateLocalAppState(Game game)
        {
            if (_localAppStateDictionary.TryGetValue(game.AppName, out var localState))
                game.LocalAppState = localState;
        }

        /// <summary>
        /// Hydrate LocalAppState for all games in the metadata dictionary
        /// </summary>
        public void HydrateAllLocalAppStates()
        {
            foreach (var game in _gameMetaDataDictionary.Values)
            {
                HydrateLocalAppState(game);
            }
        }

        public void SaveMetaData(Game game)
        {
            var jsonString = JsonSerializer.Serialize(game, CrimsonJsonContext.Default.Game);

            if (!Directory.Exists(MetaDataDirectory))
                Directory.CreateDirectory(MetaDataDirectory);

            var fileName = ResolveAppDataPath("metadata", $"{game.AppName}.json");
            File.WriteAllText(fileName, jsonString);

            // Overwrite existing entry so in-memory state stays current
            _gameMetaDataDictionary[game.AppName] = game;
        }

        public void UpdateLocalAppState(Dictionary<string, LocalAppState> installedGamesDict)
        {
            _localAppStateDictionary = installedGamesDict;

            var jsonString = JsonSerializer.Serialize(_localAppStateDictionary, CrimsonJsonContext.Default.DictionaryStringLocalAppState);

            WriteAtomically(LocalAppStateFile, jsonString);
        }

        public void AddToLocalAppState(string appName, LocalAppState appState)
        {
            _localAppStateDictionary[appName] = appState;

            var jsonString = JsonSerializer.Serialize(_localAppStateDictionary, CrimsonJsonContext.Default.DictionaryStringLocalAppState);

            WriteAtomically(LocalAppStateFile, jsonString);
        }

        // A crash or failed write leaves the previous file whole. Each writer gets its own temporary
        // file so concurrent saves cannot interleave; the last completed move wins.
        private static void WriteAtomically(string path, string contents)
        {
            var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temporary, contents);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        public string GetSettingsData()
        {
            using var fileStream = File.Open(SettingsDataFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var streamReader = new StreamReader(fileStream);
            var data = streamReader.ReadToEnd();
            fileStream.Dispose();
            return data;
        }

        public async Task SaveSettingsData(string data)
        {
            await using var fileStream = File.Open(SettingsDataFile, FileMode.Create, FileAccess.Write, FileShare.Read);
            await using var streamWriter = new StreamWriter(fileStream);
            await streamWriter.WriteAsync(data);
            streamWriter.Close();
        }

        public void SaveInstallState(string data) => WriteAtomically(InstallationStateFile, data);

        public string GetInstallState()
        {
            using var fileStream = File.Open(InstallationStateFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var streamReader = new StreamReader(fileStream);
            var data = streamReader.ReadToEnd();
            fileStream.Close();
            return data;

        }

        public async Task<DriveInfo> GetDriveInfo(string path)
        {
            try
            {
                return await Task.Run(() => _volumeResolver.GetVolume(path));
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to get drive info for path: {Path}", path);
                throw;
            }
        }

        public bool AreOnSameVolume(string firstPath, string secondPath) =>
            _volumeResolver.AreOnSameVolume(firstPath, secondPath);

        public async Task<byte[]> GetCachedManifestBytes(string appName, string version)
        {
            try
            {
                var manifestPath = GetManifestCachePath(appName, version);

                if (!File.Exists(manifestPath))
                {
                    return null;
                }

                return await File.ReadAllBytesAsync(manifestPath);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to get cached manifest bytes for app: {AppName}", appName);
                return null;
            }

        }

        public async Task CacheManifestBytes(string appName, string version, byte[] manifestBytes)
        {
            try
            {
                var manifestPath = GetManifestCachePath(appName, version);
                await File.WriteAllBytesAsync(manifestPath, manifestBytes);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Failed to cache manifest bytes for app: {AppName}", appName);
            }
        }

        private string GetManifestCachePath(string appName, string version) => ResolveAppDataPath(
            "manifests",
            $"{appName}_{version}.manifest");

        private string ResolveAppDataPath(params string[] segments) =>
            ResolvePath(AppDataPath, segments);

        private static string ResolvePath(string root, params string[] segments)
        {
            var pathParts = new string[segments.Length + 1];
            pathParts[0] = root;
            Array.Copy(segments, 0, pathParts, 1, segments.Length);
            var candidate = Path.GetFullPath(Path.Combine(pathParts));
            var relative = Path.GetRelativePath(root, candidate);
            if (relative == ".." ||
                relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                Path.IsPathRooted(relative))
                throw new InvalidOperationException("Application data path escaped its canonical root.");

            return candidate;
        }
    }

    internal sealed record LibraryCacheSnapshot(string AccountId, DateTimeOffset UpdatedAt, List<Asset> Assets);

    public sealed record CacheUsage(long ManifestBytes, long MetadataBytes, long StoreDetailsBytes, long LibraryBytes);

    internal sealed class StoreDetailsCacheSnapshot
    {
        public Dictionary<string, StoreProductDetailsCacheRecord> StoreDetails { get; set; } = new(StringComparer.Ordinal);
    }

    internal sealed record StoreProductDetailsCacheRecord(StoreProductDetails Details, DateTimeOffset SavedAt);
}
