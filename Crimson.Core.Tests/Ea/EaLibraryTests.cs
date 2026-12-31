using Crimson.Models;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaLibraryTests
{
    [Fact]
    public async Task Installed_games_report_updates_from_catalog_versions()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var library = new EaLibrary(context.Auth, context.Catalog, context.Installed, new Runtime(), Serilog.Core.Logger.None);
        Assert.Equal(InstallState.Installed, library.GetGameInfo(EaTestContext.App)!.LocalAppState!.InstallStatus);
        context.CatalogVersion = "2.0";
        await library.GetLibraryData(forceUpdate: true);
        Assert.Equal(InstallState.NeedUpdate, library.GetGameInfo(EaTestContext.App)!.LocalAppState!.InstallStatus);
    }

    [Fact]
    public async Task Offers_without_a_download_or_store_page_are_hidden_unless_installed()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var cached = await context.Catalog.GetAsync();
        var game = cached.Offers[0];
        await EaCatalogTests.WriteCache(context, cached with
        {
            Offers =
            [
                game with { GameSlug = "", Metadata = null },
                game with { OfferId = "store-game" },
                game with { OfferId = "known-game", GameSlug = "", Metadata = new EaGameMetadata() },
                game with { OfferId = "in-game-unlock", Downloadable = false },
                game with { OfferId = "product-key", PackageType = "Unpacked" },
                game with { OfferId = "internal-test", GameSlug = "", Metadata = null }
            ]
        });
        var catalog = new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector);
        var library = new EaLibrary(context.Auth, catalog, context.Installed, new Runtime(), Serilog.Core.Logger.None);

        Assert.Equal([EaTestContext.App, "ea:store-game", "ea:known-game"],
            (await library.GetLibraryData()).Select(listed => listed.AppName));
    }

    [Theory]
    [InlineData("PVZ Battle for Neighborville", "PVZ Battle for Neighborville")]
    [InlineData("\\", null)]
    [InlineData("", null)]
    public async Task Games_carry_the_folder_name_from_the_catalog(string directory, string? expected)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var cached = await context.Catalog.GetAsync();
        await EaCatalogTests.WriteCache(context, cached with { Offers = [cached.Offers[0] with { InstallationDirectory = directory }] });
        var catalog = new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector);
        var library = new EaLibrary(context.Auth, catalog, context.Installed, new Runtime(), Serilog.Core.Logger.None);

        Assert.Equal(expected, Assert.Single(await library.GetLibraryData()).StoreFolderName);
    }

    [Fact]
    public async Task A_game_another_edition_replaced_stays_listed_only_while_it_is_installed()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var cached = await context.Catalog.GetAsync();
        var edition = cached.Offers[0] with { OfferId = "new-edition" };
        await EaCatalogTests.WriteCache(context, cached with { Offers = [cached.Offers[0] with { IsReplaced = true }, edition] });
        var catalog = new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector);
        var library = new EaLibrary(context.Auth, catalog, context.Installed, new Runtime(), Serilog.Core.Logger.None);

        Assert.Equal([EaTestContext.App, "ea:new-edition"], (await library.GetLibraryData()).Select(game => game.AppName));
        await context.Installed.RemoveAsync(EaTestContext.Offer.OfferId, CancellationToken.None);
        Assert.Equal(["ea:new-edition"], (await library.GetLibraryData()).Select(game => game.AppName));
    }

    [Fact]
    public async Task Launch_reserves_the_game_until_startup_and_exit_even_if_observers_throw()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var runtime = new Runtime();
        var library = new EaLibrary(context.Auth, context.Catalog, context.Installed, runtime, Serilog.Core.Logger.None);
        context.IsRunning = library.IsRunning;
        library.GameStatusUpdated += _ => throw new InvalidOperationException("observer");
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        library.RunningStateChanged += (_, running) => { if (!running) exited.TrySetResult(); };
        var launching = library.LaunchApp(EaTestContext.App);
        await runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(library.IsRunning(EaTestContext.App));
        Assert.False(context.Installer.TryAddToQueue(new InstallItem(EaTestContext.App, ActionType.Uninstall, "")));
        runtime.Release.SetResult();
        Assert.True(await launching);
        await context.Auth.Logout();
        Assert.True(library.IsRunning(EaTestContext.App));
        runtime.Game.Exited.SetResult();
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(library.IsRunning(EaTestContext.App));
        Assert.True(runtime.Game.Disposed);
    }

    [Fact]
    public async Task Active_operations_and_unsupported_launch_bindings_are_refused()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var runtime = new Runtime();
        var library = new EaLibrary(context.Auth, context.Catalog, context.Installed, runtime, Serilog.Core.Logger.None, _ => true);
        Assert.False(await library.LaunchApp(EaTestContext.App));
        Assert.False(runtime.Entered.Task.IsCompleted);
        Assert.False(library.IsRunning(EaTestContext.App));
        Assert.Throws<EaLaunchException>(() => EaLaunch.Resolve(EaTestContext.Offer with { ContentId = "unsupported" },
            new EaInstalledGame { OfferId = "test-offer", InstallPath = context.GameRoot, ManifestPath = "__Installer/installerdata.xml", Locale = "en_US" }));
        Assert.Throws<ArgumentException>(() => library.GetGameInfo("ubisoft:test-offer"));
    }

    [Fact]
    public async Task An_independent_session_blocks_file_operations_and_duplicate_launch_after_restart()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var runtime = new Runtime { HasActiveSession = true };
        var library = new EaLibrary(context.Auth, context.Catalog, context.Installed, runtime, Serilog.Core.Logger.None);
        context.IsRunning = library.IsRunning;
        Assert.False(context.Installer.TryAddToQueue(new InstallItem(EaTestContext.App, ActionType.Repair, context.GameRoot)));
        Assert.False(await library.LaunchApp(EaTestContext.App));
        Assert.False(runtime.Entered.Task.IsCompleted);
    }

    [Fact]
    public async Task The_end_of_a_session_clears_the_running_state_of_every_EA_game()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var cached = await context.Catalog.GetAsync();
        await EaCatalogTests.WriteCache(context, cached with { Offers = [.. cached.Offers, cached.Offers[0] with { OfferId = "other-offer" }] });
        var catalog = new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector);
        var runtime = new Runtime();
        var library = new EaLibrary(context.Auth, catalog, context.Installed, runtime, Serilog.Core.Logger.None);
        Assert.Equal(2, (await library.GetLibraryData()).Count());
        var ended = new List<string>();
        library.RunningStateChanged += (id, running) => { if (!running) lock (ended) ended.Add(id); };
        var launching = library.LaunchApp(EaTestContext.App);
        await runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        runtime.Release.SetResult();
        Assert.True(await launching);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        library.RunningStateChanged += (id, running) => { if (!running && id == "ea:other-offer") exited.TrySetResult(); };
        runtime.Game.Exited.SetResult();
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lock (ended) Assert.Equal(["ea:other-offer", EaTestContext.App], ended.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Clearing_the_store_cache_fetches_store_details_again()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await context.Catalog.GetAsync();
        await context.Catalog.GetDetailsAsync(EaTestContext.App);
        var fetched = context.MediaRequests;
        Assert.True(fetched > 0);
        await context.Catalog.GetDetailsAsync(EaTestContext.App);
        Assert.Equal(fetched, context.MediaRequests);
        new EaStore(context.Catalog, new EaStoreGames(context.Api)).ClearCache();
        await context.Catalog.GetDetailsAsync(EaTestContext.App);
        Assert.True(context.MediaRequests > fetched);
    }

    private sealed class Runtime : IEaRuntime
    {
        public bool HasActiveSession { get; init; }
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Running Game { get; } = new();
        public async Task<IEaRunningGame> StartAsync(EaSession session, EaOffer offer, EaInstalledGame installed, string? battlelogArguments, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return Game;
        }
    }
    private sealed class Running : IEaRunningGame
    {
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }
        public Task Completion => Exited.Task;
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
