using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Providers.Ea;
using Crimson.Resources;
using Crimson.ViewModels;

namespace Crimson.Core.Tests.Ea;

public sealed class EaAddonTests
{
    [Fact]
    public async Task Only_add_ons_that_install_into_the_game_folder_are_offered_and_the_rest_show_as_included()
    {
        await using var context = new EaTestContext();
        context.Addons.AddRange([
            EaTestContext.Addon,
            EaTestContext.Addon with { OfferId = "in-game-unlock", Downloadable = false },
            EaTestContext.Addon with { OfferId = "already-in-the-package", InstallationDirectory = "\\Update\\Xpack2" }
        ]);
        var library = await Connect(context);

        Assert.Equal(EaTestContext.App, Assert.Single(await library.GetLibraryData()).AppName);
        var addon = Assert.Single(library.GetDlcsForGame(EaTestContext.App));
        Assert.Equal(EaTestContext.AddonApp, addon.AppName);
        Assert.True(addon.IsDlc());
        Assert.False(addon.CanLaunch);
        Assert.Equal(EaTestContext.App, library.GetBaseGameAppName(EaTestContext.AddonApp));

        await Run(context, EaTestContext.App, ActionType.Install, context.GameRoot);
        var registry = new LauncherRegistry([new EaLauncherProvider(context.Auth, library, context.Installer, context.Catalog, new EaStoreGames(context.Api))]);
        var dlcs = new GameDlcViewModel(new LauncherLibrary(registry), new LauncherInstaller(registry), new ImmediateDispatcher());
        await dlcs.LoadAsync(library.GetGameInfo(EaTestContext.App)!, CancellationToken.None);
        Assert.Equal(3, dlcs.Items.Count);
        var offered = dlcs.Items.Single(item => item.AppName == EaTestContext.AddonApp);
        Assert.Equal((false, true), (offered.IsSelected, offered.CanEdit));
        Assert.All(dlcs.Items.Where(item => item != offered), item =>
            Assert.Equal((true, false, UiStrings.Included), (item.IsSelected, item.CanEdit, item.SizeText)));
        offered.IsSelected = true;
        Assert.Equal(EaTestContext.AddonApp, Assert.Single(dlcs.GetChangePlan()).AppName);
        dlcs.Close();
    }

    [Fact]
    public async Task An_add_on_installs_into_the_game_folder_and_leaves_the_game_when_removed()
    {
        await using var context = new EaTestContext();
        context.Addons.Add(EaTestContext.Addon);
        var library = await Connect(context);
        await Run(context, EaTestContext.App, ActionType.Install, context.GameRoot);

        // The location of a queued add-on is only a hint; its game decides.
        await Run(context, EaTestContext.AddonApp, ActionType.Install, Path.Combine(context.Root, "elsewhere"));
        Assert.True(File.Exists(Maps(context.GameRoot)));
        Assert.Equal(2, context.InstallPlatform.Setups);
        var installed = context.Installed.Find("test-addon")!;
        Assert.Equal((context.GameRoot, "test-offer"), (installed.InstallPath, installed.BaseOfferId));
        Assert.Equal(InstallState.Installed, library.GetGameInfo(EaTestContext.AddonApp)!.LocalAppState!.InstallStatus);

        await Run(context, EaTestContext.App, ActionType.Repair, "");
        await Run(context, EaTestContext.AddonApp, ActionType.Uninstall, context.GameRoot);
        Assert.False(File.Exists(Maps(context.GameRoot)));
        Assert.Null(context.Installed.Find("test-addon"));
        Assert.True(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
        Assert.True(library.GetGameInfo(EaTestContext.App)!.CanLaunch);
    }

    [Fact]
    public async Task Removing_or_moving_the_game_takes_its_add_ons_along()
    {
        await using var context = new EaTestContext();
        context.Addons.Add(EaTestContext.Addon);
        await Connect(context);
        await Run(context, EaTestContext.App, ActionType.Install, context.GameRoot);
        await Run(context, EaTestContext.AddonApp, ActionType.Install, context.GameRoot);

        var moved = Path.Combine(context.Root, "moved");
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Move, context.GameRoot) { MoveLocation = moved })).Status);
        Assert.Equal(moved, context.Installed.Find("test-addon")!.InstallPath);
        Assert.True(File.Exists(Maps(moved)));

        var cleanups = new List<string>();
        context.InstallPlatform.OnCleanup = folder => { cleanups.Add(folder); return true; };
        await Run(context, EaTestContext.App, ActionType.Uninstall, "");
        // The add-on's folder is not somebody else's content, and EA's cleanup of the game covers it.
        Assert.Equal([moved], cleanups);
        Assert.Empty(context.Installed.Games);
        Assert.False(Directory.Exists(moved));
    }

    [Fact]
    public async Task An_add_on_already_in_an_imported_game_is_verified_instead_of_refused()
    {
        await using var context = new EaTestContext();
        context.Addons.Add(EaTestContext.Addon);
        await Connect(context);
        await Run(context, EaTestContext.App, ActionType.Install, context.GameRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(Maps(context.GameRoot))!);
        await File.WriteAllTextAsync(Maps(context.GameRoot), "synthetic maps");
        var written = File.GetLastWriteTimeUtc(Maps(context.GameRoot));

        await Run(context, EaTestContext.AddonApp, ActionType.Install, context.GameRoot);
        Assert.Equal(written, File.GetLastWriteTimeUtc(Maps(context.GameRoot)));
        Assert.True(context.Installed.Find("test-addon")!.Files.All(file => file.IsOwned));
    }

    [Fact]
    public async Task A_cancelled_add_on_leaves_the_files_it_found_in_the_game_folder()
    {
        await using var context = new EaTestContext();
        context.Addons.Add(EaTestContext.Addon);
        await Connect(context);
        await Run(context, EaTestContext.App, ActionType.Install, context.GameRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(Maps(context.GameRoot))!);
        await File.WriteAllTextAsync(Maps(context.GameRoot), "synthetic maps");

        context.InstallPlatform.OnSetup = () =>
        {
            context.Installer.CancelInstall(EaTestContext.AddonApp);
            throw new OperationCanceledException();
        };
        Assert.Equal(ActionStatus.Cancelled,
            (await context.Run(new InstallItem(EaTestContext.AddonApp, ActionType.Install, context.GameRoot))).Status);
        Assert.Null(context.Installed.Find("test-addon"));
        Assert.True(File.Exists(Maps(context.GameRoot)));
        Assert.False(File.Exists(Path.Combine(context.GameRoot, "__Installer", "DLC", "Xpack5", "__Installer", "installerdata.xml")));
    }

    [Fact]
    public async Task An_add_on_cannot_be_moved_away_from_its_game()
    {
        await using var context = new EaTestContext();
        context.Addons.Add(EaTestContext.Addon);
        await Connect(context);
        await Run(context, EaTestContext.App, ActionType.Install, context.GameRoot);
        await Run(context, EaTestContext.AddonApp, ActionType.Install, context.GameRoot);

        var elsewhere = Path.Combine(context.Root, "elsewhere");
        Assert.Equal(ActionStatus.Failed, (await context.Run(
            new InstallItem(EaTestContext.AddonApp, ActionType.Move, context.GameRoot) { MoveLocation = elsewhere })).Status);
        Assert.False(Directory.Exists(elsewhere));
        Assert.All(context.Installed.Games, game => Assert.Equal(context.GameRoot, game.InstallPath));
    }

    [Fact]
    public async Task An_add_on_needs_its_game_and_does_not_outlive_its_failed_install()
    {
        await using var context = new EaTestContext();
        context.Addons.Add(EaTestContext.Addon);
        await Connect(context);
        var alone = await context.Run(new InstallItem(EaTestContext.AddonApp, ActionType.Install, context.GameRoot));
        Assert.Equal((ActionStatus.Failed, "ea_addon_needs_game"), (alone.Status, alone.Failure!.Code));
        Assert.False(Directory.Exists(context.GameRoot));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fail = new TaskCompletionSource();
        context.InstallPlatform.OnSetup = () => { started.SetResult(); return fail.Task; };
        var game = context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var addon = context.Run(new InstallItem(EaTestContext.AddonApp, ActionType.Install, context.GameRoot));
        fail.SetException(new IOException("synthetic setup failure"));
        Assert.Equal(ActionStatus.Failed, (await game).Status);
        Assert.Equal(ActionStatus.Cancelled, (await addon).Status);
    }

    [Fact]
    public async Task The_game_is_busy_while_an_add_on_installs_and_a_cancelled_add_on_leaves_nothing()
    {
        await using var context = new EaTestContext();
        context.Addons.Add(EaTestContext.Addon);
        var library = await Connect(context);
        await Run(context, EaTestContext.App, ActionType.Install, context.GameRoot);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource();
        context.InstallPlatform.OnSetup = () => { started.SetResult(); return finish.Task; };
        var running = context.Run(new InstallItem(EaTestContext.AddonApp, ActionType.Install, context.GameRoot));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(EaTestContext.AddonApp, context.Installer.GetActiveOperationForGame(EaTestContext.App)!.AppName);
        Assert.Null(library.GetGameInfo(EaTestContext.AddonApp)!.LocalAppState);
        context.Installer.CancelInstall(EaTestContext.AddonApp);
        finish.SetException(new OperationCanceledException());

        Assert.Equal(ActionStatus.Cancelled, (await running).Status);
        Assert.Null(context.Installed.Find("test-addon"));
        Assert.False(File.Exists(Maps(context.GameRoot)));
        Assert.True(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
    }

    private static string Maps(string root) => Path.Combine(root, "Update", "Xpack5", "maps.sb");

    private static async Task<EaLibrary> Connect(EaTestContext context)
    {
        await context.Connect();
        await context.Catalog.GetAsync();
        var library = new EaLibrary(context.Auth, context.Catalog, context.Installed, new Runtime(), Serilog.Core.Logger.None);
        context.FindGame = library.GetGameInfo;
        return library;
    }

    private static async Task Run(EaTestContext context, string app, ActionType action, string location) =>
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(app, action, location))).Status);

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public bool TryEnqueue(Action action) { action(); return true; }
    }

    private sealed class Runtime : IEaRuntime
    {
        public Task<IEaRunningGame> StartAsync(EaSession session, EaOffer offer, EaInstalledGame installed, string? battlelogArguments, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
