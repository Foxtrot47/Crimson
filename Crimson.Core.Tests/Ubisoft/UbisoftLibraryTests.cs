﻿using System.Net;
using Crimson.Core;
using Crimson.Providers;
using Crimson.Models;
using Crimson.Providers.Ubisoft;
using Crimson.Providers.Ubisoft.Protocol;
using Crimson.Resources;
using Serilog;
using static Crimson.Core.Tests.Ubisoft.UbisoftAuthenticationTests;
using static Crimson.Providers.Ubisoft.Protocol.UbisoftWire;

namespace Crimson.Core.Tests.Ubisoft;

public class UbisoftLibraryTests
{
    private const string Manifest = "42616E0B6C54EAE6DCD49BA16CECFA004C0010A9";

    internal const string GameConfig = """
        version: 2.0
        root:
          name: l1
          thumb_image: 0f946fb03f8bdf913969d1c22df1625e.jpg
          background_image: 160159cf6a4487f5605078896c68e294.jpg
          start_game:
            online:
              executables:
              - path:
                  relative: '\bin\Game.exe'
                working_directory:
                  relative: bin
          app_id: 35c5c607-2717-47d9-9323-7df47c6e1c4d
          cloud_saves: yes
          addons:
          - id: 9
            name: l2
            thumb_image: f3fa5bffd6623a5e8ddb3ebb89415e45.jpg
        localizations:
          default:
            l1: Game
            l2: Addon
          fr-FR:
            l1: Jeu
        """;

    private const string ThirdPartyConfig = """
        version: 2.0
        root:
          name: Partner Game
          third_party_platform:
            name: steam
        """;

    private const string ComingSoonConfig = """
        version: 2.0
        root:
          name: Test Server
          uplay:
            preplayable_label: comingsoon
        """;

    internal static UbisoftOwnedProduct Product(uint id, uint type = UbisoftOwnedProduct.TypeGame,
        uint state = UbisoftOwnedProduct.StateReleased, bool owned = true, string? manifest = Manifest,
        string? config = null, uint partner = 0, uint uplayId = 0, uint[]? associations = null) =>
        new(id, owned, type, state, uplayId, 3452, config, manifest, 0, [], associations ?? [], null, null, 0, 0, 0, partner, false, 0);

    private sealed class Fixture : IAsyncDisposable
    {
        public readonly string Root = Path.Combine(Path.GetTempPath(), "crimson-ubisoft-" + Guid.NewGuid().ToString("N"));
        public UbisoftAuthentication Auth = null!;
        public UbisoftOwnershipCache Ownership = null!;
        public UbisoftInstalledStore Installed = null!;
        public UbisoftLibrary Library = null!;
        public readonly Runtime Runtime = new();
        public int Fetches;
        public Func<IReadOnlyList<UbisoftOwnedProduct>> Products = () => [];
        public Func<UbisoftSession, Task<IReadOnlyList<UbisoftOwnedProduct>>>? FetchOverride;
        public Func<DateTimeOffset> Clock = () => DateTimeOffset.UtcNow;
        public string Provider => Path.Combine(Root, "provider");

        public static async Task<Fixture> Create(string locale = "en-US", Func<string, string?>? registry = null,
            bool rememberCredentials = false)
        {
            var fixture = new Fixture();
            Directory.CreateDirectory(fixture.Root);
            var credentials = rememberCredentials
                ? new UbisoftSignInCredentialStore(fixture.Provider, new UserProtector())
                : null;
            var ticketNumber = 0;
            fixture.Auth = new UbisoftAuthentication(
                new UbisoftApi(new HttpClient(new Handler(_ => Task.FromResult(Json(new
                {
                    ticket = $"ticket-{Interlocked.Increment(ref ticketNumber)}",
                    sessionId = "sid",
                    profileId = "pid",
                    userId = "uid",
                    nameOnPlatform = "Player",
                    rememberMeTicket = "refresh",
                    expiration = DateTimeOffset.UtcNow.AddHours(3).ToString("O")
                }))))), new MemoryStore(), credentials);
            await fixture.Auth.SignIn("email", "password", rememberCredentials);
            fixture.Reset(locale, registry);
            return fixture;
        }

        /// <summary>A fresh library over the same folders, as after an application restart.</summary>
        public void Reset(string locale = "en-US", Func<string, string?>? registry = null, UbisoftCloudSaves? cloudSaves = null,
            UbisoftGameCatalog? catalog = null)
        {
            var metadata = new UbisoftMetadata(() => locale);
            Ownership = new UbisoftOwnershipCache(Provider, metadata, Auth, (session, _) =>
            {
                Interlocked.Increment(ref Fetches);
                return FetchOverride is not null ? FetchOverride(session) : Task.FromResult(Products());
            }, () => Clock());
            Installed = new UbisoftInstalledStore(Provider);
            Library = new UbisoftLibrary(Auth, Ownership, metadata, Installed, Runtime, new LoggerConfiguration().CreateLogger(),
                cloudSaves, readRegistry: registry ?? (_ => null), catalog: catalog);
        }

        public async ValueTask DisposeAsync()
        {
            await Auth.Logout();
            try { Directory.Delete(Root, true); } catch (IOException) { }
        }
    }

    /// <summary>An installed game the runtime can start.</summary>
    private static async Task InstallLaunchable(Fixture fixture)
    {
        var install = Path.Combine(fixture.Root, "Game");
        Directory.CreateDirectory(Path.Combine(install, "bin"));
        await File.WriteAllTextAsync(Path.Combine(install, "bin", "Game.exe"), "fixture");
        await File.WriteAllTextAsync(Path.Combine(install, "bin", "uplay_r1_loader64.dll"), "fixture");
        fixture.Products = () => [Product(1, config: GameConfig)];
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame { ProductId = 1, InstallPath = install, ManifestId = Manifest });
        await fixture.Library.GetLibraryData();
    }

    [Fact]
    public async Task OwnershipCacheRoundTripsProductsWithoutSecrets()
    {
        // Raw InitializeRsp: success, owned_games{owned_game{product_id, cd_key, ..., configuration, latest_manifest, encryption_key}}.
        var game = Message(Integer(1, 2688), Text(2, "CDKEY-SECRET-1234"), Integer(5, 3452), Integer(8, 0), Integer(13, 3),
            Integer(16, 3962), Integer(16, 3672), Text(17, GameConfig), Integer(19, 2688), Integer(20, 1), Text(21, Manifest),
            Text(24, "ENCRYPTION-SECRET"), Integer(25, 7), Bytes(26, Message(Integer(1, 7), Text(2, "Live"))),
            Text(31, "35c5c607-2717-47d9-9323-7df47c6e1c4d"));
        var raw = Message(Integer(1, 1), Bytes(2, Bytes(1, game)));
        var products = UbisoftOwnershipService.ParseProducts(UbisoftOwnershipService.Sanitize(raw));

        await using var fixture = await Fixture.Create();
        fixture.Products = () => products;
        var session = fixture.Auth.Session!;
        await fixture.Ownership.RefreshAsync(session);

        var file = await File.ReadAllTextAsync(Path.Combine(fixture.Provider, "ownership.json"));
        Assert.DoesNotContain("CDKEY-SECRET", file);
        Assert.DoesNotContain("ENCRYPTION-SECRET", file);

        fixture.Reset();
        var cached = Assert.Single(await fixture.Ownership.LoadAsync(session.UserId));
        var original = Assert.Single(products);
        Assert.Equal(original.ProductId, cached.ProductId);
        Assert.Equal(original.LatestManifest, cached.LatestManifest);
        Assert.Equal(original.Configuration, cached.Configuration);
        Assert.Equal(original.DownloadId, cached.DownloadId);
        Assert.Equal(original.Associations, cached.Associations);
        Assert.Equal(original.AppId, cached.AppId);
        Assert.Equal("Live", Assert.Single(cached.Branches).Name);
        Assert.Empty(await fixture.Ownership.LoadAsync("someone-else"));
        Assert.Equal(1, fixture.Fetches);
    }

    [Fact]
    public async Task ProjectionShowsOwnedGamesAndAddonsAndGatesInstallability()
    {
        await using var fixture = await Fixture.Create();
        fixture.Products = () =>
        [
            Product(1, config: GameConfig),
            Product(2, type: 5),
            Product(3, type: 11),
            Product(4, owned: false),
            Product(5, state: UbisoftOwnedProduct.StateExpired),
            Product(6, manifest: null),
            Product(7, config: ThirdPartyConfig),
            Product(8, partner: 1), // licence redeemed through Epic Games; Ubisoft still serves the build
            Product(9, type: UbisoftOwnedProduct.TypeAddon),
            Product(10, state: UbisoftOwnedProduct.StateDownloadable),
            Product(11, config: ThirdPartyConfig),
            Product(12, state: UbisoftOwnedProduct.StatePreReleased, config: ComingSoonConfig),
            Product(13, config: ComingSoonConfig), // Siege keeps the label after release
        ];
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame { ProductId = 11, InstallPath = fixture.Root, ManifestId = Manifest });
        var games = (await fixture.Library.GetLibraryData()).ToDictionary(game => game.AppName);

        // A copy bound to another store is listed only while installed.
        Assert.Equal(new[] { "ubisoft:1", "ubisoft:10", "ubisoft:11", "ubisoft:12", "ubisoft:13", "ubisoft:5", "ubisoft:6",
            "ubisoft:8", "ubisoft:9" }, games.Keys.Order(StringComparer.Ordinal));
        Assert.True(games["ubisoft:1"].CanInstall);
        Assert.True(games["ubisoft:10"].CanInstall);
        Assert.False(games["ubisoft:5"].CanInstall);
        Assert.False(games["ubisoft:6"].CanInstall);
        Assert.False(games["ubisoft:11"].CanInstall);
        Assert.Equal((true, false), (games["ubisoft:12"].IsComingSoon, games["ubisoft:12"].CanInstall));
        Assert.Equal((false, true), (games["ubisoft:13"].IsComingSoon, games["ubisoft:13"].CanInstall));
        Assert.True(games["ubisoft:8"].CanInstall);

        var addon = games["ubisoft:9"];
        Assert.True(addon.IsDownloadableContent);
        Assert.Equal("Addon", addon.AppTitle);
        Assert.Equal("ubisoft:1", fixture.Library.GetBaseGameAppName("ubisoft:9"));
        Assert.Equal("ubisoft:9", Assert.Single(fixture.Library.GetDlcsForGame("ubisoft:1")).AppName);
        Assert.Throws<ArgumentException>(() => fixture.Library.GetGameInfo("epic:1"));
    }

    [Fact]
    public async Task TitlesAndArtworkFollowTheUiLanguage()
    {
        await using var fixture = await Fixture.Create("fr-FR");
        fixture.Products = () => [Product(1, config: GameConfig), Product(12)];
        var games = (await fixture.Library.GetLibraryData()).ToDictionary(game => game.AppName);

        Assert.Equal("Jeu", games["ubisoft:1"].AppTitle);
        Assert.Equal(UbisoftProductConfig.AssetUrl("0f946fb03f8bdf913969d1c22df1625e.jpg"), games["ubisoft:1"].CoverImageUrl);
        Assert.Equal(UbisoftProductConfig.AssetUrl("160159cf6a4487f5605078896c68e294.jpg"), games["ubisoft:1"].LandscapeImageUrl);
        Assert.Equal(UbisoftMetadata.Placeholder(12), games["ubisoft:12"].AppTitle);
        Assert.Equal("Jeu", fixture.Ownership.GetTitle(1));
    }

    [Fact]
    public async Task InstalledBuildOlderThanTheLatestManifestNeedsAnUpdate()
    {
        await using var fixture = await Fixture.Create();
        fixture.Products = () => [Product(1, config: GameConfig), Product(2, config: GameConfig)];
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame { ProductId = 1, InstallPath = fixture.Root, ManifestId = "OLD" });
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame { ProductId = 2, InstallPath = fixture.Root, ManifestId = Manifest.ToLowerInvariant() });
        var games = (await fixture.Library.GetLibraryData()).ToDictionary(game => game.AppName);

        Assert.Equal(InstallState.NeedUpdate, games["ubisoft:1"].LocalAppState!.InstallStatus);
        Assert.Equal(InstallState.Installed, games["ubisoft:2"].LocalAppState!.InstallStatus);

        LauncherGame? updated = null;
        fixture.Library.GameStatusUpdated += game => updated = game;
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame { ProductId = 1, InstallPath = fixture.Root, ManifestId = Manifest });
        Assert.Equal(InstallState.Installed, updated?.LocalAppState?.InstallStatus);
    }

    [Fact]
    public async Task ColdStartShowsTheCachedLibraryAndObsoleteCatalogFilesAreRemoved()
    {
        await using var fixture = await Fixture.Create();
        fixture.Products = () => [Product(1, config: GameConfig)];
        await fixture.Library.GetLibraryData();
        Directory.CreateDirectory(fixture.Provider);
        foreach (var name in new[] { "catalog.bin", "manifests.json", "metadata.json" })
            await File.WriteAllTextAsync(Path.Combine(fixture.Provider, name), "obsolete");

        fixture.Reset();
        var refreshed = new TaskCompletionSource<IReadOnlyList<UbisoftOwnedProduct>>();
        fixture.Products = () => refreshed.Task.GetAwaiter().GetResult();
        var cached = Assert.Single(await fixture.Library.GetLibraryData());
        Assert.Equal("ubisoft:1", cached.AppName);
        Assert.Equal("Game", cached.AppTitle);
        foreach (var name in new[] { "catalog.bin", "manifests.json", "metadata.json" })
            Assert.False(File.Exists(Path.Combine(fixture.Provider, name)));
        refreshed.SetResult([Product(1, config: GameConfig)]);
    }

    [Fact]
    public async Task TheSettledLibraryWaitsForUbisoftInsteadOfShowingTheCachedList()
    {
        await using var fixture = await Fixture.Create();
        fixture.Products = () => [Product(1, config: GameConfig)];
        await fixture.Library.GetLibraryData();

        fixture.Reset();
        fixture.Products = () => [Product(1, config: GameConfig), Product(2, config: GameConfig)];

        Assert.Equal(2, (await fixture.Library.GetSettledLibraryData()).Count());
    }

    [Fact]
    public async Task TheSettledLibraryFallsBackToTheCachedListWhenUbisoftCannotBeReached()
    {
        await using var fixture = await Fixture.Create();
        fixture.Products = () => [Product(1, config: GameConfig)];
        await fixture.Library.GetLibraryData();

        fixture.Reset();
        fixture.FetchOverride = _ => Task.FromException<IReadOnlyList<UbisoftOwnedProduct>>(new IOException());

        Assert.Equal("ubisoft:1", Assert.Single(await fixture.Library.GetSettledLibraryData()).AppName);
    }

    [Fact]
    public async Task ARenewedSessionKeepsTheLibraryLoadedForTheSameAccount()
    {
        await using var fixture = await Fixture.Create();
        var released = new TaskCompletionSource<IReadOnlyList<UbisoftOwnedProduct>>();
        fixture.Products = () => released.Task.GetAwaiter().GetResult();
        var loading = Task.Run(() => fixture.Library.GetLibraryData());
        SpinWait.SpinUntil(() => Volatile.Read(ref fixture.Fetches) == 1, TimeSpan.FromSeconds(10));

        // The launch extension replaces the session object while the list is still loading.
        await fixture.Auth.SignIn("email", "password", false);
        released.SetResult([Product(1, config: GameConfig)]);

        Assert.Equal("ubisoft:1", Assert.Single(await loading).AppName);
    }

    [Fact]
    public async Task AStaleLibraryIsRefreshedInTheBackground()
    {
        await using var fixture = await Fixture.Create();
        fixture.Products = () => [Product(1, config: GameConfig)];
        await fixture.Library.GetLibraryData();
        Assert.Single(await fixture.Library.GetLibraryData());
        Assert.Equal(1, Volatile.Read(ref fixture.Fetches));

        // The list fetched now is already older than the staleness window by the next read.
        fixture.Clock = () => DateTimeOffset.UtcNow - TimeSpan.FromMinutes(21);
        await fixture.Library.GetLibraryData(forceUpdate: true);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Library.LibraryUpdated += games => { if (games.Count() == 2) refreshed.TrySetResult(); };
        fixture.Products = () => [Product(1, config: GameConfig), Product(2, config: GameConfig)];

        Assert.Single(await fixture.Library.GetLibraryData());
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, Volatile.Read(ref fixture.Fetches));
    }

    [Fact]
    public async Task AnEmptyOwnershipReplyKeepsTheLibraryAndTheCachedFile()
    {
        await using var fixture = await Fixture.Create();
        fixture.Products = () => [Product(1, config: GameConfig)];
        await fixture.Library.GetLibraryData();

        fixture.Products = () => [];
        Assert.Equal("ubisoft:1", Assert.Single(await fixture.Library.GetLibraryData(forceUpdate: true)).AppName);

        fixture.Reset();
        var cached = await fixture.Ownership.LoadAsync(fixture.Auth.Session!.UserId);
        Assert.Equal(1u, Assert.Single(cached).ProductId);
    }

    [Fact]
    public async Task LaunchStartsTheConfiguredExecutableWithOwnedAddons()
    {
        await using var fixture = await Fixture.Create();
        var install = Path.Combine(fixture.Root, "Game");
        Directory.CreateDirectory(Path.Combine(install, "bin"));
        await File.WriteAllTextAsync(Path.Combine(install, "bin", "Game.exe"), "fixture");
        await File.WriteAllTextAsync(Path.Combine(install, "bin", "uplay_r1_loader64.dll"), "fixture");
        fixture.Products = () => [Product(1, config: GameConfig), Product(9, type: UbisoftOwnedProduct.TypeAddon)];
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame
        {
            ProductId = 1, InstallPath = install, ManifestId = Manifest, Languages = ["fr-FR"]
        });
        await fixture.Library.GetLibraryData();

        Assert.True(await fixture.Library.LaunchApp("ubisoft:1"), fixture.Library.LastLaunchError);
        var plan = fixture.Runtime.Plan!;
        Assert.Equal(Path.Combine(install, "bin", "Game.exe"), plan.Executable);
        Assert.Equal(Path.Combine(install, "bin"), plan.WorkingDirectory);
        Assert.Equal("35c5c607-2717-47d9-9323-7df47c6e1c4d", plan.ApplicationId);
        Assert.Equal("fr-FR", plan.Language);
        Assert.Equal(new uint[] { 9 }, plan.AddonIds);
        Assert.True(fixture.Library.IsRunning("ubisoft:1"));
        Assert.Equal(InstallState.Playing, fixture.Library.GetGameInfo("ubisoft:1")!.LocalAppState!.InstallStatus);
        Assert.False(await fixture.Library.LaunchApp("ubisoft:1"));
    }

    [Fact]
    public async Task AnInstallNeedingRepairCannotLaunch()
    {
        await using var fixture = await Fixture.Create();
        var install = Path.Combine(fixture.Root, "Broken");
        Directory.CreateDirectory(Path.Combine(install, "bin"));
        await File.WriteAllTextAsync(Path.Combine(install, "bin", "Game.exe"), "fixture");
        await File.WriteAllTextAsync(Path.Combine(install, "bin", "uplay_r1_loader64.dll"), "fixture");
        fixture.Products = () => [Product(1, config: GameConfig)];
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame
        {
            ProductId = 1, InstallPath = install, ManifestId = Manifest, NeedsRepair = true
        });
        await fixture.Library.GetLibraryData();

        var game = fixture.Library.GetGameInfo("ubisoft:1")!;
        Assert.False(game.CanLaunch);
        Assert.Equal(InstallState.Broken, game.LocalAppState!.InstallStatus);
        Assert.False(await fixture.Library.LaunchApp("ubisoft:1"));
        Assert.Null(fixture.Runtime.Plan);
    }

    [Fact]
    public async Task GameWithoutALoaderIsNotStarted()
    {
        await using var fixture = await Fixture.Create();
        var install = Path.Combine(fixture.Root, "Legacy");
        Directory.CreateDirectory(Path.Combine(install, "bin"));
        await File.WriteAllTextAsync(Path.Combine(install, "bin", "Game.exe"), "fixture");
        fixture.Products = () => [Product(1, config: GameConfig)];
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame { ProductId = 1, InstallPath = install, ManifestId = Manifest });
        await fixture.Library.GetLibraryData();

        Assert.False(await fixture.Library.LaunchApp("ubisoft:1"));
        Assert.Null(fixture.Runtime.Plan);
    }

    [Fact]
    public async Task AThrowingObserverDoesNotBlockTheNextLaunch()
    {
        await using var fixture = await Fixture.Create();
        await InstallLaunchable(fixture);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Library.RunningStateChanged += (_, running) => { if (!running) stopped.TrySetResult(); };
        fixture.Library.RunningStateChanged += (_, _) => throw new InvalidOperationException("observer");
        fixture.Library.GameStatusUpdated += _ => throw new InvalidOperationException("observer");

        Assert.True(await fixture.Library.LaunchApp("ubisoft:1"), fixture.Library.LastLaunchError);
        fixture.Runtime.Game!.End();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(fixture.Library.IsRunning("ubisoft:1"));
        Assert.True(await fixture.Library.LaunchApp("ubisoft:1"), fixture.Library.LastLaunchError);
    }

    [Fact]
    public async Task TheGameStaysRunningUntilTheSaveUploadAfterExitFinishes()
    {
        await using var fixture = await Fixture.Create();
        var requests = 0;
        var uploading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new UbisoftApi(new HttpClient(new Handler(async _ =>
        {
            // The first entity read is the sync before launch; the second is the one after exit.
            if (Interlocked.Increment(ref requests) > 1)
            {
                uploading.TrySetResult();
                await upload.Task;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })));
        fixture.Reset(cloudSaves: new UbisoftCloudSaves(fixture.Provider, api, new HttpClient(), new NoSigner(),
            new LoggerConfiguration().CreateLogger()));
        await InstallLaunchable(fixture);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Library.RunningStateChanged += (_, running) => { if (!running) stopped.TrySetResult(); };

        Assert.True(await fixture.Library.LaunchApp("ubisoft:1"), fixture.Library.LastLaunchError);
        fixture.Runtime.Game!.End();
        await uploading.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(fixture.Library.IsRunning("ubisoft:1"));
        Assert.False(await fixture.Library.LaunchApp("ubisoft:1"));
        Assert.Equal(UiStrings.UbisoftGameAlreadyRunning, fixture.Library.LastLaunchError);

        upload.SetResult();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(fixture.Library.IsRunning("ubisoft:1"));
    }

    [Fact]
    public async Task RefusedDemuxTicketDuringBackgroundRefreshSignsOutWhenReconnectIsUnavailable()
    {
        await using var fixture = await Fixture.Create();
        fixture.Products = () => [Product(1, config: GameConfig)];
        fixture.Clock = () => DateTimeOffset.UtcNow - TimeSpan.FromMinutes(21);
        await fixture.Library.GetLibraryData();

        var signedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Auth.StatusChanged += status => { if (status == AuthenticationStatus.LoggedOut) signedOut.TrySetResult(); };
        fixture.FetchOverride = _ => throw new UbisoftDemuxException(
            UbisoftDemuxFailure.Expired, "Ubisoft Demux authentication failed (Expired).", authenticationFailed: true);

        await fixture.Library.GetLibraryData();
        await signedOut.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(AuthenticationStatus.LoggedOut, fixture.Auth.AuthenticationStatus);
    }

    [Fact]
    public async Task RefusedDemuxTicketReplaysRememberedSignInAndRetriesOwnershipRefresh()
    {
        await using var fixture = await Fixture.Create(rememberCredentials: true);
        var initialTicket = fixture.Auth.Session!.Ticket;
        var attempts = 0;
        fixture.FetchOverride = session =>
        {
            attempts++;
            if (session.Ticket == initialTicket)
                throw new UbisoftDemuxException(UbisoftDemuxFailure.Expired, "expired", authenticationFailed: true);
            return Task.FromResult<IReadOnlyList<UbisoftOwnedProduct>>([Product(1, config: GameConfig)]);
        };

        var games = (await fixture.Library.GetLibraryData(forceUpdate: true)).ToList();

        Assert.Equal(2, attempts);
        Assert.Equal("ubisoft:1", Assert.Single(games).AppName);
        Assert.Equal(AuthenticationStatus.LoggedIn, fixture.Auth.AuthenticationStatus);
        Assert.NotEqual(initialTicket, fixture.Auth.Session!.Ticket);
    }

    [Fact]
    public async Task ARuntimeFailureAfterLaunchIsPublishedWithoutTechnicalText()
    {
        await using var fixture = await Fixture.Create();
        await InstallLaunchable(fixture);
        var failed = new TaskCompletionSource<(string AppName, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Library.GameFailed += (appName, message) => failed.TrySetResult((appName, message));

        Assert.True(await fixture.Library.LaunchApp("ubisoft:1"), fixture.Library.LastLaunchError);
        fixture.Runtime.Game!.End(new InvalidOperationException("Operation is not valid due to the current state."));

        Assert.Equal(("ubisoft:1", UiStrings.UbisoftLaunchFailed), await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private const string PublishedConfig = """
        version: 2.0
        root:
          name: l1
          description: Local text
          installer:
            publisher: Ubisoft Montreal
          space_id: 11111111-1111-1111-1111-111111111111
        localizations:
          default:
            l1: Game
        """;

    /// <summary>A library whose catalog answers GraphQL through <paramref name="answer"/>.</summary>
    private static async Task<Fixture> CatalogFixture(Func<string, HttpRequestMessage, HttpResponseMessage> answer)
    {
        var fixture = await Fixture.Create();
        var catalog = new UbisoftGameCatalog(new UbisoftApi(new HttpClient(new Handler(async request =>
            answer(await request.Content!.ReadAsStringAsync(), request)))), () => "fr-FR");
        fixture.Reset(catalog: catalog);
        fixture.Products = () => [Product(1, config: PublishedConfig)];
        await fixture.Library.GetLibraryData();
        return fixture;
    }

    [Fact]
    public async Task GameDetailsCombineUbisoftConnectFactsWithTheConfiguredPublisher()
    {
        var gameRequests = 0;
        string? locale = null;
        await using var fixture = await CatalogFixture((body, request) =>
        {
            Assert.Equal("/v1/profiles/me/uplay/graphql", request.RequestUri!.AbsolutePath);
            Assert.Contains("11111111-1111-1111-1111-111111111111", body);
            if (body.Contains("playTime", StringComparison.Ordinal))
                return Json(new { data = new { game = new { viewer = new { meta = new { playTime = 7200 } } } } });
            Interlocked.Increment(ref gameRequests);
            locale = request.Headers.GetValues("Ubi-LocaleCode").Single();
            return Json(new { data = new { game = new
            {
                name = "Game", description = "Gateway text", releaseDate = "2020-10-08T07:54:43Z",
                websiteUrl = "https://game.ubisoft.com",
            } } });
        });
        await fixture.Installed.SaveAsync(new UbisoftInstalledGame { ProductId = 1, InstallPath = fixture.Root, ManifestId = Manifest });

        var details = await fixture.Library.GetStoreProductDetails("ubisoft:1");
        await fixture.Library.GetStoreProductDetails("ubisoft:1");

        Assert.NotNull(details);
        Assert.Equal("Ubisoft Montreal", details.PublisherName);
        Assert.Equal("Gateway text", details.LongDescription);
        Assert.Equal(new DateTimeOffset(2020, 10, 8, 7, 54, 43, TimeSpan.Zero), details.ReleaseDate);
        Assert.Equal("https://game.ubisoft.com/", details.WebsiteUrl);
        Assert.Equal(1, gameRequests);
        Assert.Equal("fr-FR", locale);
        Assert.Equal(7200L, await fixture.Library.GetGamePlaytimeSeconds("ubisoft:1"));
        Assert.Equal("42616e0b6c54", fixture.Library.GetGameDetails("ubisoft:1")!.InstalledVersion);
    }

    [Fact]
    public async Task AGatewayFailureKeepsConfigurationFactsAndIsRetried()
    {
        var attempts = 0;
        await using var fixture = await CatalogFixture((_, _) => Interlocked.Increment(ref attempts) == 1
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : Json(new { data = new { game = new { description = "Game", releaseDate = "2020-10-08T07:54:43Z" } } }));

        var failed = await fixture.Library.GetStoreProductDetails("ubisoft:1");
        var retried = await fixture.Library.GetStoreProductDetails("ubisoft:1");

        Assert.Equal("Ubisoft Montreal", failed!.PublisherName);
        Assert.Equal("Local text", failed.LongDescription);
        Assert.Null(failed.ReleaseDate);
        Assert.NotNull(retried!.ReleaseDate);
        // A description that only repeats the title falls back to the configuration's text.
        Assert.Equal("Local text", retried.LongDescription);
    }

    [Fact]
    public async Task AnUnknownSpaceHasNoGatewayFacts()
    {
        await using var fixture = await CatalogFixture((_, _) => Json(new
        {
            errors = new[] { new { message = "Could not find games", extensions = new { code = "NOT_FOUND" } } },
            data = (object?)null,
        }));

        var details = await fixture.Library.GetStoreProductDetails("ubisoft:1");

        Assert.Null(details!.ReleaseDate);
        Assert.Equal("Ubisoft Montreal", details.PublisherName);
        Assert.Null(await fixture.Library.GetGamePlaytimeSeconds("ubisoft:1"));
    }

    [Fact]
    public async Task StorePageLinkIsNullUntilCatalogDataArrivesThenUsesTheGatewaysWebsite()
    {
        await using var fixture = await CatalogFixture((_, _) => Json(new
        {
            data = new { game = new { websiteUrl = "https://store.ubisoft.com/us/trackmania/123.html" } },
        }));

        Assert.Null(fixture.Library.GetStorePageUri("ubisoft:1"));
        await fixture.Library.GetStoreProductDetails("ubisoft:1");

        Assert.Equal("https://store.ubisoft.com/us/trackmania/123.html", fixture.Library.GetStorePageUri("ubisoft:1")!.AbsoluteUri);
    }

    [Fact]
    public async Task StorePageLinkIsNullWhenTheGatewaysWebsiteIsNotTheUbisoftStore()
    {
        await using var fixture = await CatalogFixture((_, _) => Json(new
        {
            data = new { game = new { websiteUrl = "https://game.ubisoft.com" } },
        }));

        await fixture.Library.GetStoreProductDetails("ubisoft:1");

        Assert.Null(fixture.Library.GetStorePageUri("ubisoft:1"));
    }

    private sealed class UserProtector : IUserCredentialProtector
    {
        public string Protect(string value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));
        public string Unprotect(string value) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(value));
    }

    internal sealed class Runtime : IUbisoftRuntime
    {
        public UbisoftLaunchPlan? Plan;
        public Running? Game;
        public Task<IUbisoftRunningGame> Start(UbisoftSession session, UbisoftLaunchPlan plan, CancellationToken token)
        {
            Plan = plan;
            Game = new Running();
            return Task.FromResult<IUbisoftRunningGame>(Game);
        }
    }

    internal sealed class Running : IUbisoftRunningGame
    {
        private readonly TaskCompletionSource _complete = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => _complete.Task;

        /// <summary>The game exits, or the runtime fails with <paramref name="error"/>.</summary>
        public void End(Exception? error = null)
        {
            if (error is null) _complete.TrySetResult();
            else _complete.TrySetException(error);
        }

        public ValueTask DisposeAsync() { _complete.TrySetResult(); return ValueTask.CompletedTask; }
    }

    private sealed class NoSigner : IUbisoftCloudSaveSigner
    {
        public Task<IReadOnlyList<UbisoftSignedRequest>> SignAsync(UbisoftSession session, uint productId,
            UbisoftCloudSaveMethod method, IReadOnlyList<UbisoftCloudSaveItem> items, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<UbisoftSignedRequest>>([]);
    }
}
