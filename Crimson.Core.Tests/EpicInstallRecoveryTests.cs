using Crimson.Core;
using Crimson.Models;
using Crimson.Repository;
using Crimson.Utils;
using Serilog;

namespace Crimson.Tests;

/// <summary>
/// Runs real install jobs whose chunk download never answers, so a job stays mid-transfer the way it
/// would when Crimson is killed. A second manager over the same app data stands in for the next start.
/// </summary>
public sealed class EpicInstallRecoveryTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"crimson-install-recovery-{Guid.NewGuid():N}");
    private readonly Serilog.Core.Logger _logger = new LoggerConfiguration().CreateLogger();
    private readonly List<EpicInstallManager> _installers = [];
    private readonly List<HttpClient> _clients = [];

    private string DataPath => Path.Combine(_root, "data");
    private string GamesPath => Path.Combine(_root, "games");
    private string GamePath => Path.Combine(GamesPath, "test");

    public EpicInstallRecoveryTests()
    {
        var storage = new Storage(_logger, DataPath, GamesPath);
        var game = new Game
        {
            AppName = "test",
            AppTitle = "Test Game",
            BaseUrls = ["https://download.epicgames.com/Builds/Org/test/default"],
            AssetInfos = new AssetInfos { Windows = new Asset {
                AppName = "test", Namespace = "test", CatalogItemId = "test", BuildVersion = "1.0"
            } },
            Metadata = new Metadata { Id = "test", KeyImages = [] },
            LocalAppState = new LocalAppState { AppName = "test", InstallStatus = InstallState.NotInstalled, CachedManifestVersion = "1.0" }
        };
        storage.SaveMetaData(game);
        storage.AddToLocalAppState(game.AppName, game.LocalAppState);
        storage.CacheManifestBytes("test", "1.0", ManifestBytes()).GetAwaiter().GetResult();
    }

    [Fact]
    public async Task InstallInterruptedMidTransferIsRestoredOnNextStart()
    {
        var (first, handler) = Start();
        first.AddToQueue(new InstallItem("test", ActionType.Install, GamePath));
        await handler.Started.Task.WaitAsync(Timeout);

        var (next, _) = Start();
        await next.LoadPendingInstalls();

        var restored = Assert.IsType<InstallItem>(next.CurrentInstall);
        Assert.Equal(ActionType.Install, restored.Action);
        Assert.Equal(GamePath, restored.Location);
        Assert.Equal(ActionStatus.Paused, restored.Status);
    }

    [Fact]
    public async Task CancellingFreshInstallKeepsUserFileAtManifestPathAndClearsPendingRecord()
    {
        var userFile = WriteUserFile();
        var (installer, handler) = Start();
        installer.AddToQueue(new InstallItem("test", ActionType.Install, GamePath));
        await handler.Started.Task.WaitAsync(Timeout);
        Assert.True(File.Exists(Path.Combine(GamePath, "empty.txt")));

        installer.CancelInstall("test");
        await WaitUntilIdle(installer);
        Assert.Null(installer.CurrentInstall);

        Assert.Equal("user notes", await File.ReadAllTextAsync(userFile));
        Assert.False(File.Exists(Path.Combine(GamePath, "empty.txt")));
        Assert.Equal(ActionStatus.Cancelled, Assert.Single(installer.GetHistoryOperations()).Status);
        var (restarted, _) = Start();
        await restarted.LoadPendingInstalls();
        Assert.Null(restarted.CurrentInstall);
    }

    [Fact]
    public async Task CancellingRestoredInstallKeepsFilesThatPredatedIt()
    {
        var userFile = WriteUserFile();
        var (first, handler) = Start();
        first.AddToQueue(new InstallItem("test", ActionType.Install, GamePath));
        await handler.Started.Task.WaitAsync(Timeout);
        var (next, _) = Start();
        await next.LoadPendingInstalls();

        await next.StopProcessing().WaitAsync(Timeout);

        Assert.Null(next.CurrentInstall);
        Assert.Equal(ActionStatus.Cancelled, Assert.Single(next.GetHistoryOperations()).Status);
        Assert.Equal("user notes", await File.ReadAllTextAsync(userFile));
        Assert.False(File.Exists(Path.Combine(GamePath, "empty.txt")));
    }

    private string WriteUserFile()
    {
        Directory.CreateDirectory(GamePath);
        var path = Path.Combine(GamePath, "readme.txt");
        File.WriteAllText(path, "user notes");
        return path;
    }

    private (EpicInstallManager Installer, HeldContentHandler Handler) Start()
    {
        var storage = new Storage(_logger, DataPath, GamesPath);
        var handler = new HeldContentHandler();
        var http = new HttpClient(handler);
        _clients.Add(http);
        var repository = new OfflineRepository();
        var library = new EpicLibraryManager(_logger, repository, storage,
            new EpicAuthManager(_logger, storage, new TestCredentialProtector(), http));
        var installer = new EpicInstallManager(_logger, library, repository, storage,
            new EpicDownloadManager(_logger, http), null!, new AllowPermission());
        _installers.Add(installer);
        return (installer, handler);
    }

    private static async Task WaitUntilIdle(EpicInstallManager installer)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (installer.CurrentInstall is not null && DateTime.UtcNow < deadline)
            await Task.Delay(20);
    }

    // readme.txt needs the held chunk, so the install never writes it; empty.txt has no chunks and is
    // created by the install before any download starts.
    private static byte[] ManifestBytes()
    {
        const string guid = "00000001000000020000000300000004";
        var json = $$"""
            {
              "ManifestFileVersion":"{{Encode(BitConverter.GetBytes(13))}}",
              "bIsFileData":false,
              "AppID":"{{Encode(BitConverter.GetBytes(42))}}",
              "AppNameString":"test",
              "BuildVersionString":"1.0",
              "LaunchExeString":"readme.txt",
              "LaunchCommand":"",
              "PrereqIds":[],
              "PrereqName":"",
              "PrereqPath":"",
              "PrereqArgs":"",
              "FileManifestList":[{
                "Filename":"readme.txt",
                "FileHash":"{{Encode(new byte[20])}}",
                "FileChunkParts":[{
                  "Guid":"{{guid}}",
                  "Offset":"{{Encode(BitConverter.GetBytes(0))}}",
                  "Size":"{{Encode(BitConverter.GetBytes(31))}}"
                }]
              },{
                "Filename":"empty.txt",
                "FileHash":"{{Encode(new byte[20])}}",
                "FileChunkParts":[]
              }],
              "ChunkHashList":{"{{guid}}":"{{Encode(BitConverter.GetBytes(0L))}}"},
              "ChunkShaList":{"{{guid}}":"{{new string('0', 40)}}"},
              "DataGroupList":{"{{guid}}":"{{Encode([8])}}"},
              "ChunkFilesizeList":{"{{guid}}":"{{Encode(BitConverter.GetBytes(97L))}}"}
            }
            """;
        return System.Text.Encoding.UTF8.GetBytes(json);
    }

    // Epic JSON manifests encode numbers as little-endian bytes, three decimal digits each.
    private static string Encode(IEnumerable<byte> bytes) => string.Concat(bytes.Select(value => value.ToString("D3")));

    public void Dispose()
    {
        foreach (var installer in Enumerable.Reverse(_installers))
        {
            if (installer.CurrentInstall is not null)
            {
                installer.StopProcessing().GetAwaiter().GetResult();
                WaitUntilIdle(installer).GetAwaiter().GetResult();
            }
            installer.Dispose();
        }
        foreach (var client in _clients) client.Dispose();
        _logger.Dispose();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class HeldContentHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            throw new OperationCanceledException(cancellationToken);
        }
    }

    private sealed class AllowPermission : IInstallPermissionChecker
    {
        public InstallPermissionCheckResult Check(string folderPath) => new(true);
    }

    private sealed class OfflineRepository : IEpicGamesRepository
    {
        public Task<GetManifestUrlData> GetManifestUrls(string nameSpace, string catalogItem, string appName, string platform = "Windows", string label = "Live", CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> GetGameManifest(GetManifestUrlData data, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Metadata> FetchGameMetaData(string nameSpace, string catalogItemId) => throw new NotSupportedException();
        public Task<long?> FetchGamePlaytimeSeconds(string appName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StoreProductDetails?> FetchStoreProductDetails(string nameSpace, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<Asset>> FetchGameAssets(string platform = "Windows", string label = "Live") => throw new NotSupportedException();
        public Task<IReadOnlyList<StoreSearchResult>> SearchStore(string query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DownloadFileAsync(string url, string destinationPath) => throw new NotSupportedException();
        public Task<string> GetGameToken() => throw new NotSupportedException();
        public Task<byte[]?> GetOwnershipToken(string nameSpace, string catalogItemId) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, CloudSaveFileEntry>?> GetCloudSaveFilesAsync(string appName, bool manifestsOnly, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, CloudSaveFileEntry>?> CreateCloudSaveFilesAsync(string appName, IReadOnlyList<string> files, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]?> DownloadCloudSaveFileAsync(string readLink, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> UploadCloudSaveFileAsync(string writeLink, byte[] data, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
