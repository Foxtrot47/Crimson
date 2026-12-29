using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Repository;
using Crimson.Utils;
using Crimson.ViewModels;
using Serilog;

namespace Crimson.Tests;

public sealed class GameDlcViewModelTests : IDisposable
{
    private readonly DlcTestFixture _fixture = new();

    [Fact]
    public async Task LoadShowsInstalledStateAndLeavesUnknownSizesBlank()
    {
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);

        Assert.Equal(2, viewModel.Items.Count);
        Assert.True(viewModel.Items.Single(item => item.AppName == "epic:installed").IsSelected);
        Assert.False(viewModel.Items.Single(item => item.AppName == "epic:available").IsSelected);
        Assert.All(viewModel.Items, item => Assert.Equal(string.Empty, item.SizeText));
        Assert.True(viewModel.CanEdit);
        Assert.False(viewModel.CanApply);
    }

    [Fact]
    public async Task CheckboxChangesStayStagedUntilApplyAndSurviveSearch()
    {
        _fixture.SetCurrent("unrelated");
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);
        viewModel.Items.Single(item => item.AppName == "epic:available").IsSelected = true;
        viewModel.Items.Single(item => item.AppName == "epic:installed").IsSelected = false;
        viewModel.SearchText = "Available";

        Assert.Single(viewModel.Items);
        Assert.True(viewModel.CanApply);
        Assert.Empty(_fixture.Installer.GetQueueOperations());
        var plan = viewModel.GetChangePlan();
        Assert.Equal(2, plan.Count);
        Assert.Contains(plan, item => item.AppName == "epic:available" && item.Action == ActionType.Install);
        Assert.Contains(plan, item => item.AppName == "epic:installed" && item.Action == ActionType.Uninstall);
        Assert.All(plan, item => Assert.Equal(_fixture.BasePath, item.Location));

        viewModel.ApplyChanges();

        Assert.Equal(2, _fixture.Installer.GetQueueOperations().Count);
    }

    [Fact]
    public async Task ReturningCheckboxToOriginalStateClearsPendingChanges()
    {
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);
        var item = viewModel.Items.Single(row => row.AppName == "epic:available");
        item.IsSelected = true;
        Assert.True(viewModel.CanApply);
        item.IsSelected = false;

        Assert.False(viewModel.HasChanges);
        Assert.False(viewModel.CanApply);
        Assert.Empty(viewModel.GetChangePlan());
    }

    [Fact]
    public async Task RelatedOperationDisablesChangesAndApplyRechecksCurrentState()
    {
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);
        viewModel.Items.Single(item => item.AppName == "epic:available").IsSelected = true;
        _fixture.SetCurrent("installed");

        Assert.Throws<InvalidOperationException>(() => viewModel.ApplyChanges());
        Assert.False(viewModel.CanApply);
        Assert.All(viewModel.Items, item => Assert.False(item.CanEdit));
        Assert.Empty(_fixture.Installer.GetQueueOperations());
    }

    [Fact]
    public async Task RemovalsUseTheDlcTrackedPathRatherThanAssumingTheBasePath()
    {
        _fixture.InstalledDlc.LocalAppState!.InstallPath = Path.Combine(_fixture.Root, "separate-dlc");
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);
        viewModel.Items.Single(item => item.AppName == "epic:installed").IsSelected = false;

        var plan = Assert.Single(viewModel.GetChangePlan());
        Assert.Equal(_fixture.InstalledDlc.LocalAppState.InstallPath, plan.Location);
    }

    [Fact]
    public void ChangePlanRejectsUnknownDlcAndMissingBaseInstallation()
    {
        var choice = new GameDlcItem { AppName = "epic:unknown", Title = "Unknown", IsSelected = true };
        Assert.Throws<InvalidOperationException>(() =>
            GameDlcViewModel.CreateChangePlan(_fixture.BaseEntry, [choice], []));
        _fixture.BaseGame.LocalAppState!.InstallStatus = InstallState.NotInstalled;
        Assert.Throws<InvalidOperationException>(() =>
            GameDlcViewModel.CreateChangePlan(_fixture.BaseEntry, [], []));
    }

    [Fact]
    public async Task CachedManifestSuppliesSizeWithoutNetworkRequests()
    {
        await _fixture.Cache("installed", "dlc-build");
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);

        Assert.Equal("0.00 MiB", viewModel.Items.Single(item => item.AppName == "epic:installed").SizeText);
        Assert.Equal(string.Empty, viewModel.Items.Single(item => item.AppName == "epic:available").SizeText);
    }

    [Fact]
    public async Task RecordedSizeAboveTwoGiBDoesNotRequireCachedManifest()
    {
        _fixture.InstalledDlc.LocalAppState!.InstallSize = 5L * 1024 * 1024 * 1024;

        Assert.Equal(5L * 1024 * 1024 * 1024, await _fixture.Installer.GetCachedInstallSizeBytes("installed"));
        var json = JsonSerializer.Serialize(_fixture.InstalledDlc.LocalAppState);
        Assert.Equal(5L * 1024 * 1024 * 1024, JsonSerializer.Deserialize<LocalAppState>(json)!.InstallSize);
    }

    [Fact]
    public void ManifestStateRecordsFullInstalledSizeAs64BitBytes()
    {
        var manifest = new Manifest
        {
            ManifestMeta = new ManifestMeta(),
            FileManifestList = new FileManifestList()
        };
        manifest.FileManifestList.Elements.Add(new FileManifest { Filename = "one.bin", FileSize = 3L * 1024 * 1024 * 1024 });
        manifest.FileManifestList.Elements.Add(new FileManifest { Filename = "two.bin", FileSize = 2L * 1024 * 1024 * 1024 });
        var method = typeof(EpicInstallManager).GetMethod("ApplyManifestState", BindingFlags.NonPublic | BindingFlags.Static)!;

        method.Invoke(null, [new InstallItem("installed", ActionType.Install, _fixture.BasePath),
            _fixture.InstalledDlc, _fixture.InstalledDlc.LocalAppState!, manifest]);

        Assert.Equal(5L * 1024 * 1024 * 1024, _fixture.InstalledDlc.LocalAppState!.InstallSize);
    }

    [Fact]
    public async Task ClosingDiscardsQueuedSizeResults()
    {
        await _fixture.Cache("installed", "dlc-build");
        var dispatcher = new QueuedDispatcher();
        var viewModel = _fixture.ViewModel(dispatcher);
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);
        var item = viewModel.Items.Single(row => row.AppName == "epic:installed");
        viewModel.Close();
        dispatcher.Flush();

        Assert.Equal(string.Empty, item.SizeText);
    }

    [Fact]
    public async Task DlcListExcludesCachedItemsNotOwnedByTheCurrentAccount()
    {
        _fixture.SetOwned("base", "available");
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);

        Assert.Equal("epic:available", Assert.Single(viewModel.Items).AppName);
    }

    [Fact]
    public async Task ApplyRechecksOwnershipBeforeQueueingChanges()
    {
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);
        viewModel.Items.Single(item => item.AppName == "epic:available").IsSelected = true;
        _fixture.SetOwned("base", "installed");

        Assert.Throws<InvalidOperationException>(() => viewModel.ApplyChanges());
        Assert.Empty(_fixture.Installer.GetQueueOperations());
    }

    [Fact]
    public async Task SearchWithoutMatchesHasAnExplicitEmptyState()
    {
        var viewModel = _fixture.ViewModel();
        await viewModel.LoadAsync(_fixture.BaseEntry, CancellationToken.None);
        viewModel.SearchText = "not a DLC title";
        Assert.True(viewModel.IsEmpty);
        Assert.Equal("No matching DLC.", viewModel.EmptyMessage);
    }

    public void Dispose() => _fixture.Dispose();

    private sealed class QueuedDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _callbacks = new();
        public bool TryEnqueue(Action callback) { _callbacks.Enqueue(callback); return true; }
        public void Flush() { while (_callbacks.TryDequeue(out var callback)) callback(); }
    }
}

public sealed class DlcUninstallTests : IDisposable
{
    private readonly DlcTestFixture _fixture = new();

    [Fact]
    public async Task RemovingDlcKeepsBaseAndSiblingFiles()
    {
        await _fixture.Cache("base", "base-build", "shared.bin", "base.bin");
        _fixture.Storage.GameMetaDataDictionary["available"].LocalAppState!.InstallStatus = InstallState.Installed;
        _fixture.Storage.GameMetaDataDictionary["available"].LocalAppState!.Version = "sibling-build";
        await _fixture.Cache("available", "sibling-build", "sibling-shared.bin");
        var target = Manifest.ReadAll(DlcTestFixture.ManifestBytes("shared.bin", "sibling-shared.bin", "dlc-only.bin"));
        var install = new InstallItem("installed", ActionType.Uninstall, _fixture.BasePath);

        await _fixture.Invoke("PrepareDlcUninstallTasks", install, target);

        var task = Assert.Single(_fixture.IoTasks());
        Assert.Equal(Path.Combine(_fixture.BasePath, "dlc-only.bin"), task.DestinationFilePath);
    }

    [Fact]
    public async Task MissingProtectedManifestBlocksRemovalBeforeAnyDeletionIsQueued()
    {
        var target = Manifest.ReadAll(DlcTestFixture.ManifestBytes("dlc-only.bin"));
        var install = new InstallItem("installed", ActionType.Uninstall, _fixture.BasePath);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            _fixture.Invoke("PrepareDlcUninstallTasks", install, target));
        Assert.Empty(_fixture.IoTasks());
    }

    [Fact]
    public async Task DlcRemovalUsesInstalledManifestInsteadOfLatestCatalogManifest()
    {
        await _fixture.Cache("base", "base-build", "shared.bin");
        await _fixture.Cache("installed", "dlc-build", "shared.bin", "old-dlc.bin");
        _fixture.Queue().Add(new InstallItem("installed", ActionType.Uninstall, _fixture.BasePath));

        await _fixture.Invoke("PrepareTasks", false, null!);

        var task = Assert.Single(_fixture.IoTasks());
        Assert.Equal(Path.Combine(_fixture.BasePath, "old-dlc.bin"), task.DestinationFilePath);
    }

    [Fact]
    public async Task TraversalInDlcManifestBlocksAllDeletionTasks()
    {
        await _fixture.Cache("base", "base-build");
        var target = Manifest.ReadAll(DlcTestFixture.ManifestBytes("valid.bin", "../outside.bin"));

        await Assert.ThrowsAsync<InvalidDataException>(() => _fixture.Invoke("PrepareDlcUninstallTasks",
            new InstallItem("installed", ActionType.Uninstall, _fixture.BasePath), target));
        Assert.Empty(_fixture.IoTasks());
    }

    [Fact]
    public async Task BaseRemovalIncludesDlcExclusiveFilesAndDeduplicatesSharedFiles()
    {
        await _fixture.Cache("installed", "dlc-build", "shared.bin", "dlc-only.bin");
        var manifest = Manifest.ReadAll(DlcTestFixture.ManifestBytes("base.bin", "shared.bin"));

        await _fixture.Invoke("PrepareBaseUninstallTasks", new InstallItem("base", ActionType.Uninstall, _fixture.BasePath),
            _fixture.BaseGame, manifest);

        Assert.Equal(3, _fixture.IoTasks().Length);
        Assert.Contains(_fixture.IoTasks(), task => task.DestinationFilePath == Path.Combine(_fixture.BasePath, "dlc-only.bin"));
    }

    [Fact]
    public async Task BaseRemovalUsesInstalledBuildAndIncludesNestedDlcFiles()
    {
        var nested = Path.Combine(_fixture.BasePath, "dlc");
        Directory.CreateDirectory(nested);
        _fixture.InstalledDlc.LocalAppState!.InstallPath = nested;
        await _fixture.Cache("base", "base-build", "old-base.bin");
        await _fixture.Cache("installed", "dlc-build", "addon.bin");
        _fixture.Queue().Add(new InstallItem("base", ActionType.Uninstall, _fixture.BasePath));

        await _fixture.Invoke("PrepareTasks", false, null!);

        Assert.Equal(2, _fixture.IoTasks().Length);
        Assert.Contains(_fixture.IoTasks(), task => task.DestinationFilePath == Path.Combine(_fixture.BasePath, "old-base.bin"));
        Assert.Contains(_fixture.IoTasks(), task => task.DestinationFilePath == Path.Combine(nested, "addon.bin"));
    }

    [Fact]
    public async Task MissingDlcManifestBlocksBaseRemovalBeforeAnyDeletionIsQueued()
    {
        var manifest = Manifest.ReadAll(DlcTestFixture.ManifestBytes("base.bin"));
        await Assert.ThrowsAsync<InvalidDataException>(() => _fixture.Invoke("PrepareBaseUninstallTasks",
            new InstallItem("base", ActionType.Uninstall, _fixture.BasePath), _fixture.BaseGame, manifest));
        Assert.Empty(_fixture.IoTasks());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MovingBaseUpdatesSameAndNestedDlcPaths(bool nested)
    {
        var dlcPath = nested ? Path.Combine(_fixture.BasePath, "dlc") : _fixture.BasePath;
        Directory.CreateDirectory(dlcPath);
        _fixture.InstalledDlc.LocalAppState!.InstallPath = dlcPath;
        var destination = Path.Combine(_fixture.Root, "moved-game");
        var item = new InstallItem("base", ActionType.Move, _fixture.BasePath) { MoveLocation = destination };

        InvokeSynchronous("PrepareMoveTasks", item);
        InvokeSynchronous("CompleteMove", item, _fixture.BaseGame, _fixture.BaseGame.LocalAppState!);

        var expected = nested ? Path.Combine(destination, "dlc") : destination;
        Assert.Equal(expected, _fixture.InstalledDlc.LocalAppState.InstallPath);
        Assert.True(Directory.Exists(expected));
        Assert.Equal(expected, _fixture.Storage.LocalAppStateDictionary["installed"].InstallPath);
    }

    [Fact]
    public void BaseRemovalClearsRelatedDlcStateButPreservesSeparatelyInstalledContent()
    {
        var outside = _fixture.Storage.GameMetaDataDictionary["available"];
        outside.LocalAppState!.InstallStatus = InstallState.Installed;
        outside.LocalAppState.InstallPath = Path.Combine(_fixture.Root, "separate");
        var item = new InstallItem("base", ActionType.Uninstall, _fixture.BasePath);

        InvokeSynchronous("CompleteUninstall", item, _fixture.BaseGame, _fixture.BaseGame.LocalAppState!);

        Assert.Equal(InstallState.NotInstalled, _fixture.InstalledDlc.LocalAppState!.InstallStatus);
        Assert.Null(_fixture.InstalledDlc.LocalAppState.InstallPath);
        Assert.Null(_fixture.InstalledDlc.LocalAppState.Version);
        Assert.Equal(InstallState.Installed, outside.LocalAppState.InstallStatus);
    }

    [Fact]
    public void MovingBasePreservesSeparatelyInstalledDlcPath()
    {
        var outside = Path.Combine(_fixture.Root, "separate");
        _fixture.InstalledDlc.LocalAppState!.InstallPath = outside;
        var destination = Path.Combine(_fixture.Root, "moved-game");
        var item = new InstallItem("base", ActionType.Move, _fixture.BasePath) { MoveLocation = destination };

        InvokeSynchronous("PrepareMoveTasks", item);
        InvokeSynchronous("CompleteMove", item, _fixture.BaseGame, _fixture.BaseGame.LocalAppState!);

        Assert.Equal(outside, _fixture.InstalledDlc.LocalAppState.InstallPath);
    }

    [Fact]
    public void FailedBaseMoveDoesNotChangeDlcPaths()
    {
        var original = _fixture.InstalledDlc.LocalAppState!.InstallPath;
        var item = new InstallItem("base", ActionType.Move, _fixture.BasePath) { MoveLocation = _fixture.BasePath };

        Assert.Throws<TargetInvocationException>(() => InvokeSynchronous("PrepareMoveTasks", item));
        Assert.Equal(original, _fixture.InstalledDlc.LocalAppState.InstallPath);
    }

    private void InvokeSynchronous(string method, params object[] arguments) => typeof(EpicInstallManager)
        .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_fixture.Installer, arguments);

    [Fact]
    public async Task DlcRemovalPreservesNestedInstalledContent()
    {
        await _fixture.Cache("base", "base-build");
        var sibling = _fixture.Storage.GameMetaDataDictionary["available"].LocalAppState!;
        sibling.InstallStatus = InstallState.Installed;
        sibling.Version = "sibling-build";
        sibling.InstallPath = Path.Combine(_fixture.BasePath, "nested");
        Directory.CreateDirectory(sibling.InstallPath);
        await _fixture.Cache("available", "sibling-build", "shared.bin");
        var target = Manifest.ReadAll(DlcTestFixture.ManifestBytes("nested/shared.bin", "dlc-only.bin"));

        await _fixture.Invoke("PrepareDlcUninstallTasks", new InstallItem("installed", ActionType.Uninstall, _fixture.BasePath), target);

        var task = Assert.Single(_fixture.IoTasks());
        Assert.Equal(Path.Combine(_fixture.BasePath, "dlc-only.bin"), task.DestinationFilePath);
    }

    public void Dispose() => _fixture.Dispose();
}

internal sealed class DlcTestFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"crimson-dlc-management-{Guid.NewGuid():N}");
    public string BasePath => Path.Combine(Root, "game");
    private readonly Serilog.Core.Logger _logger = new LoggerConfiguration().CreateLogger();
    private readonly HttpClient _http = new();
    private readonly List<GameDlcViewModel> _viewModels = [];
    public Storage Storage { get; }
    public EpicLibraryManager Library { get; }
    public EpicInstallManager Installer { get; }
    public EpicInstallDiscovery EpicDiscovery { get; }
    // Shared launcher services around the same Epic engines, used by presentation tests.
    public EpicHost Shared { get; }
    public string EpicRecordsPath => Path.Combine(Root, "epic-records");
    public Game BaseGame { get; }
    public LauncherGame BaseEntry => EpicLauncherProvider.ToLauncherGame(BaseGame);
    public Game InstalledDlc { get; }

    public DlcTestFixture()
    {
        Directory.CreateDirectory(BasePath);
        Storage = new Storage(_logger, Path.Combine(Root, "data"), BasePath);
        BaseGame = Game("base", null, InstallState.Installed, "base-build");
        InstalledDlc = Game("installed", "base-id", InstallState.Installed, "dlc-build");
        var available = Game("available", "base-id", InstallState.NotInstalled, null);
        foreach (var game in new[] { BaseGame, InstalledDlc, available })
        {
            Storage.SaveMetaData(game);
            Storage.AddToLocalAppState(game.AppName, game.LocalAppState!);
        }
        var repository = new NoNetworkRepository();
        Library = new EpicLibraryManager(_logger, repository, Storage, new EpicAuthManager(_logger, Storage, new TestCredentialProtector(), _http));
        EpicDiscovery = new EpicInstallDiscovery(EpicRecordsPath);
        Installer = new EpicInstallManager(_logger, Library, repository, Storage, null!, null!, new AllowPermission(), EpicDiscovery);
        Shared = EpicHost.Create(Root, Library, Installer, repository);
        SetOwned("base", "installed", "available");
    }

    public void SetOwned(params string[] appNames)
    {
        typeof(EpicLibraryManager).GetField("_ownedAppNames", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(Library, appNames.ToHashSet(StringComparer.Ordinal));
        typeof(EpicLibraryManager).GetField("_ownedAccountGeneration", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(Library, Storage.AccountGeneration);
    }

    public GameDlcViewModel ViewModel(IUiDispatcher? dispatcher = null)
    {
        var viewModel = new GameDlcViewModel(Shared.Library, Shared.Installer, dispatcher ?? new ImmediateDispatcher());
        _viewModels.Add(viewModel);
        return viewModel;
    }

    public void SetCurrent(string appName) => typeof(EpicInstallManager).GetProperty(nameof(EpicInstallManager.CurrentInstall))!
        .SetValue(Installer, new InstallItem(appName, ActionType.Install, BasePath) { Status = ActionStatus.Processing });

    public List<InstallItem> Queue() => (List<InstallItem>)typeof(EpicInstallManager)
        .GetField("_installQueue", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Installer)!;

    /// <summary>The queued file work, which stays queued.</summary>
    public IoTask[] IoTasks()
    {
        var queue = (Channel<IoTask>)typeof(EpicInstallManager)
            .GetField("_ioQueue", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Installer)!;
        var tasks = new List<IoTask>();
        while (queue.Reader.TryRead(out var task)) tasks.Add(task);
        foreach (var task in tasks) Assert.True(queue.Writer.TryWrite(task));
        return [.. tasks];
    }

    public Task Invoke(string method, params object[] args) => (Task)typeof(EpicInstallManager)
        .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(Installer, args)!;

    public Task Cache(string appName, string version, params string[] files) =>
        Storage.CacheManifestBytes(appName, version, ManifestBytes(files));

    public static byte[] ManifestBytes(params string[] files) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        FileManifestList = files.Select(file => new { Filename = file, FileHash = new string('0', 60), FileChunkParts = Array.Empty<object>() }),
        ChunkHashList = new Dictionary<string, string>(),
        ChunkShaList = new Dictionary<string, string>(),
        DataGroupList = new Dictionary<string, string>(),
        ChunkFilesizeList = new Dictionary<string, string>()
    }));

    private Game Game(string appName, string? mainGameId, InstallState state, string? version) => new()
    {
        AppName = appName,
        AppTitle = appName == "available" ? "Available DLC" : appName,
        AssetInfos = new AssetInfos { Windows = new Asset { AppName = appName, CatalogItemId = appName + "-id", Namespace = "synthetic", BuildVersion = "latest-build" } },
        Metadata = new Metadata { Id = appName + "-id", KeyImages = [], MainGameItem = mainGameId is null ? null! : new MainGameItem { Id = mainGameId } },
        LocalAppState = new LocalAppState { AppName = appName, InstallStatus = state, InstallPath = BasePath, Version = version! }
    };

    public void Dispose()
    {
        foreach (var viewModel in _viewModels) viewModel.Close();
        Installer.Dispose();
        _http.Dispose();
        _logger.Dispose();
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool TryEnqueue(Action callback) { callback(); return true; }
    }

    private sealed class AllowPermission : IInstallPermissionChecker
    {
        public InstallPermissionCheckResult Check(string folderPath) => new(true);
    }

    private sealed class NoNetworkRepository : IEpicGamesRepository
    {
        public Task<Metadata> FetchGameMetaData(string nameSpace, string catalogItemId) => throw new NotSupportedException();
        public Task<StoreProductDetails?> FetchStoreProductDetails(string nameSpace, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long?> FetchGamePlaytimeSeconds(string appName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IEnumerable<Asset>> FetchGameAssets(string platform = "Windows", string label = "Live") => throw new NotSupportedException();
        public Task<IReadOnlyList<StoreSearchResult>> SearchStore(string query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> GetGameManifest(GetManifestUrlData data, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DownloadFileAsync(string url, string destinationPath) => throw new NotSupportedException();
        public Task<string> GetGameToken() => throw new NotSupportedException();
        public Task<byte[]?> GetOwnershipToken(string nameSpace, string catalogItemId) => throw new NotSupportedException();
        public Task<GetManifestUrlData> GetManifestUrls(string nameSpace, string catalogItem, string appName, string platform = "Windows", string label = "Live", CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, CloudSaveFileEntry>?> GetCloudSaveFilesAsync(string appName, bool manifestsOnly, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<string, CloudSaveFileEntry>?> CreateCloudSaveFilesAsync(string appName, IReadOnlyList<string> files, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]?> DownloadCloudSaveFileAsync(string readLink, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> UploadCloudSaveFileAsync(string writeLink, byte[] data, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
