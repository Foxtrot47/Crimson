using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Providers.Ea;
using Crimson.Resources;
using Crimson.Utils;
using System.Text.Json;

namespace Crimson.Core.Tests.Ea;

public sealed class EaInstallerTests
{
    [Fact]
    public async Task Install_verify_repair_and_uninstall_preserve_unowned_files()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot) { Languages = ["fr_FR"] });
        Assert.Equal(ActionStatus.Success, result.Status);
        Assert.True(File.Exists(Path.Combine(context.GameRoot, "audio", "fr", "voice.bin")));
        Assert.False(File.Exists(Path.Combine(context.GameRoot, "audio", "en", "voice.bin")));
        Assert.False(context.Installed.Find("test-offer")!.SetupPending);
        Assert.Equal(1, context.InstallPlatform.Setups);
        var game = Path.Combine(context.GameRoot, "game.exe");
        await File.WriteAllTextAsync(game, "broken");
        await File.WriteAllTextAsync(Path.Combine(context.GameRoot, "save.dat"), "player save");
        Assert.Equal(ActionStatus.Failed, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Verify, ""))).Status);
        Assert.True(context.Installed.Find("test-offer")!.NeedsRepair);
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Repair, ""))).Status);
        Assert.Equal("synthetic game data", await File.ReadAllTextAsync(game));
        Assert.False(context.Installed.Find("test-offer")!.NeedsRepair);
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.Null(context.Installed.Find("test-offer"));
        Assert.Equal("player save", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "save.dat")));
        Assert.False(File.Exists(game));
    }

    [Fact]
    public async Task Uninstall_removes_the_record_even_when_shortcut_cleanup_fails()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        context.FindGame = app => new LauncherGame { Id = GameId.Parse(app), AppTitle = EaTestContext.Offer.Title };
        context.ShortcutRemovalError = new IOException("synthetic locked shortcut");
        var errors = new ConcurrentQueue<OperationSnapshot>();
        context.Installer.OperationError += errors.Enqueue;
        var result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""));
        Assert.Equal(ActionStatus.Success, result.Status);
        Assert.Null(context.Installed.Find("test-offer"));
        var notice = Assert.Single(errors);
        Assert.Equal("shortcut_cleanup_failed", notice.Failure!.Code);
        Assert.False(notice.ShowErrorDialog);
    }

    [Theory]
    [InlineData(ActionType.Uninstall)]
    [InlineData(ActionType.Repair)]
    public async Task Files_locked_by_EAs_setup_are_unlocked_once_before_they_are_touched(ActionType action)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var setup = Path.Combine(context.GameRoot, "__Installer");
        var game = Path.Combine(context.GameRoot, "game.exe");
        foreach (var file in Directory.GetFiles(setup)) await File.WriteAllTextAsync(file, "damaged");
        var locked = true;
        context.PermissionCheck = folder => new InstallPermissionCheckResult(!locked || folder != setup);

        // Declining the prompt must leave the game as it was.
        context.InstallPlatform.OnUnlock = _ => throw new UnauthorizedAccessException();
        Assert.Equal(ActionStatus.Failed, (await context.Run(new InstallItem(EaTestContext.App, action, ""))).Status);
        Assert.True(File.Exists(game));
        Assert.All(Directory.GetFiles(setup), file => Assert.Equal("damaged", File.ReadAllText(file)));

        var unlocked = new List<string>();
        context.InstallPlatform.OnUnlock = folder =>
        {
            unlocked.Add(folder);
            locked = false;
            return Task.CompletedTask;
        };
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, action, ""))).Status);
        Assert.Equal([setup], unlocked);
        Assert.Equal(action == ActionType.Repair, Directory.Exists(setup));
    }

    [Fact]
    public async Task A_repair_that_leaves_EAs_setup_files_alone_does_not_ask_to_unlock_them()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        await File.WriteAllTextAsync(Path.Combine(context.GameRoot, "game.exe"), "damaged");
        context.PermissionCheck = folder => new InstallPermissionCheckResult(!folder.EndsWith("__Installer", StringComparison.Ordinal));
        context.InstallPlatform.OnUnlock = _ => throw new UnauthorizedAccessException();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Repair, ""))).Status);
    }

    [Fact]
    public async Task Uninstall_runs_EAs_cleanup_before_removing_files_and_stops_when_the_user_answers_No()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        // PunkBuster's downloads do not count as somebody else's files.
        Directory.CreateDirectory(Path.Combine(context.GameRoot, "pb"));
        var game = Path.Combine(context.GameRoot, "game.exe");

        context.InstallPlatform.OnCleanup = _ => false;
        Assert.Equal(ActionStatus.Cancelled, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.True(File.Exists(game));
        Assert.False(context.Installed.Find("test-offer")!.NeedsRepair);

        context.InstallPlatform.OnCleanup = folder =>
        {
            Assert.True(File.Exists(game));
            Directory.Delete(folder, recursive: true);
            return true;
        };
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.Null(context.Installed.Find("test-offer"));
        Assert.False(Directory.Exists(context.GameRoot));
    }

    [Fact]
    public async Task Uninstall_succeeds_when_another_program_still_uses_the_empty_game_folder()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        // Waits for input, with the game folder as its working directory.
        using var program = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c set /p wait=")
        {
            WorkingDirectory = context.GameRoot, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        })!;
        try
        {
            Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
            Assert.Null(context.Installed.Find("test-offer"));
            Assert.Empty(Directory.EnumerateFileSystemEntries(context.GameRoot));
        }
        finally
        {
            program.Kill();
            await program.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task EAs_cleanup_never_runs_on_a_folder_that_holds_something_else()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var other = Path.Combine(Directory.CreateDirectory(Path.Combine(context.GameRoot, "Another Game")).FullName, "other.exe");
        await File.WriteAllTextAsync(other, "other");
        var cleanups = 0;
        context.InstallPlatform.OnCleanup = _ => ++cleanups > 0;
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.Equal(0, cleanups);
        Assert.True(File.Exists(other));
        Assert.False(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
    }

    [Fact]
    public async Task A_partly_failed_uninstall_keeps_the_record_and_requires_repair()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(
            new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot) { Languages = ["en_US"] })).Status);
        var blocked = Path.Combine(context.GameRoot, "audio", "en", "voice.bin");
        var folder = Path.GetDirectoryName(blocked)!;
        if (OperatingSystem.IsWindows()) File.SetAttributes(blocked, FileAttributes.ReadOnly);
        else File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        OperationSnapshot result;
        try { result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, "")); }
        finally
        {
            if (OperatingSystem.IsWindows()) File.SetAttributes(blocked, FileAttributes.Normal);
            else File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Assert.Equal(ActionStatus.Failed, result.Status);
        Assert.False(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
        Assert.True(File.Exists(blocked));
        Assert.True(context.Installed.Find("test-offer")!.NeedsRepair);
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.Null(context.Installed.Find("test-offer"));
        Assert.False(File.Exists(blocked));
    }

    [Fact]
    public async Task Write_access_is_required_to_install_but_not_to_import()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.PermissionCheck = _ => new InstallPermissionCheckResult(false, nameof(UnauthorizedAccessException));
        var install = await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        Assert.Equal(ActionStatus.Failed, install.Status);
        Assert.Equal("permission_denied", install.Failure!.Code);
        Assert.False(Directory.Exists(context.GameRoot));
        Assert.Equal(0, context.RangeRequests);
        var installer = Path.Combine(context.GameRoot, "__Installer");
        Directory.CreateDirectory(installer);
        await File.WriteAllTextAsync(Path.Combine(installer, "installerdata.xml"), EaTestContext.Manifest);
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Import, context.GameRoot))).Status);
        Assert.NotNull(context.Installed.Find("test-offer"));
    }

    [Theory]
    [InlineData(ConnectionRetry.Retries, ActionStatus.Success)]
    [InlineData(ConnectionRetry.Retries + 1, ActionStatus.Failed)]
    public async Task An_install_waits_out_a_short_outage_before_it_asks_for_the_package(int failures, ActionStatus expected)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await context.Catalog.GetAsync();
        var requests = 0;
        context.BeforeDownload = () =>
        {
            if (++requests <= failures) throw new HttpRequestException("synthetic outage");
        };
        var result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        Assert.Equal(expected, result.Status);
        if (expected == ActionStatus.Failed) Assert.Equal(ConnectionRetry.Retries + 1, requests);
    }

    [Fact]
    public async Task A_refused_package_is_asked_for_once()
    {
        await using var context = new EaTestContext { DownloadRefused = true };
        await context.Connect();
        await context.Catalog.GetAsync();
        var requests = 0;
        context.BeforeDownload = () => requests++;
        var result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        Assert.Equal("ea_not_downloadable", result.Failure!.Code);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task Download_timeouts_fail_the_job_with_an_error_dialog_after_bounded_retries()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.CdnResponse = _ => throw new TaskCanceledException("synthetic client timeout");
        var errors = new ConcurrentQueue<OperationSnapshot>();
        context.Installer.OperationError += errors.Enqueue;
        var result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        Assert.Equal(ActionStatus.Failed, result.Status);
        Assert.Equal("network_unavailable", result.Failure!.Code);
        Assert.True(result.Failure.CanRetry);
        Assert.Equal(ConnectionRetry.Retries + 1, context.RangeRequests);
        Assert.True(Assert.Single(errors).ShowErrorDialog);
    }

    [Fact]
    public async Task Signing_out_during_a_download_fails_the_job_instead_of_cancelling_it()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Task? logout = null;
        context.Installer.OperationUpdated += snapshot =>
        {
            if (logout is null && snapshot.Phase == OperationPhase.Transferring) logout = context.Auth.Logout();
        };
        var result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        await logout!;
        Assert.Equal(ActionStatus.Failed, result.Status);
        Assert.Equal("ea_account_changed", result.Failure!.Code);
    }

    [Fact]
    public async Task Pause_and_cancel_cannot_rewrite_a_finished_operation()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.Installer.OperationUpdated += snapshot =>
        {
            if (snapshot.Status != ActionStatus.Success) return;
            context.Installer.PauseInstall();
            context.Installer.CancelInstall(EaTestContext.App);
        };
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        Assert.Equal(ActionStatus.Success, Assert.Single(context.Installer.GetHistoryOperations()).Status);
        Assert.Null(context.Installer.GetActiveOperationForGame(EaTestContext.App));
    }

    [Fact]
    public async Task Cancelling_is_published_while_setup_is_still_running()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.InstallPlatform.OnSetup = () =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        var statuses = new ConcurrentQueue<ActionStatus>();
        context.Installer.OperationUpdated += snapshot => statuses.Enqueue(snapshot.Status);
        var installing = context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        context.Installer.CancelInstall(EaTestContext.App);
        Assert.Contains(ActionStatus.Cancelling, statuses);
        release.TrySetResult();
        Assert.False((await installing).IsActive);
    }

    [Fact]
    public async Task A_corrupt_install_record_is_preserved_and_does_not_block_the_library_or_installs()
    {
        await using var context = new EaTestContext();
        Directory.CreateDirectory(context.ProviderRoot);
        var file = Path.Combine(context.ProviderRoot, "installed.json");
        await File.WriteAllTextAsync(file, "{ not json");
        await context.Installed.LoadAsync();
        Assert.Empty(context.Installed.Games);
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        Assert.Equal("{ not json", await File.ReadAllTextAsync(file + ".corrupt"));
        Assert.NotNull(context.Installed.Find("test-offer"));
    }

    [Fact]
    public async Task Install_into_nonempty_folder_is_refused_without_overwriting_anything()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Directory.CreateDirectory(context.GameRoot);
        await File.WriteAllTextAsync(Path.Combine(context.GameRoot, "game.exe"), "unowned");
        var result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        Assert.Equal(ActionStatus.Failed, result.Status);
        Assert.Equal("ea_folder_not_empty", result.Failure!.Code);
        Assert.Equal("unowned", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "game.exe")));
        Assert.Equal(0, context.RangeRequests);
    }

    [Fact]
    public async Task Import_requires_matching_identity_and_marks_missing_files_for_repair()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var folder = Path.Combine(context.GameRoot, "__Installer");
        Directory.CreateDirectory(folder);
        var manifest = Path.Combine(folder, "installerdata.xml");
        await File.WriteAllTextAsync(manifest, EaTestContext.Manifest.Replace("1019521", "wrong-game"));
        Assert.NotNull(await context.Installer.ValidateImportLocation(EaTestContext.App, context.GameRoot));
        await File.WriteAllTextAsync(manifest, EaTestContext.Manifest);
        Assert.Null(await context.Installer.ValidateImportLocation(EaTestContext.App, context.GameRoot));
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Import, context.GameRoot))).Status);
        Assert.True(context.Installed.Find("test-offer")!.NeedsRepair);
        Assert.False(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
        Assert.Equal(0, context.InstallPlatform.Setups);
        var untracked = Path.Combine(context.GameRoot, "game.exe");
        await File.WriteAllTextAsync(untracked, "player data");
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.Equal("player data", await File.ReadAllTextAsync(untracked));
    }

    [Theory]
    [InlineData("fr-FR", "en")]
    [InlineData("en-US", "fr")]
    public async Task An_import_uses_the_language_the_game_was_installed_in(string displayLanguage, string installed)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var files = new Dictionary<string, byte[]>
        {
            ["__Installer/installerdata.xml"] = Encoding.UTF8.GetBytes(EaTestContext.Manifest),
            ["game.exe"] = Encoding.UTF8.GetBytes("synthetic game data"),
            [$"audio/{installed}/voice.bin"] = installed == "en" ? [1, 2, 3] : [4, 5, 6],
            ["unassigned.bin"] = [7, 8]
        };
        foreach (var (name, bytes) in files)
        {
            var path = Path.Combine(context.GameRoot, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes);
        }
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(displayLanguage);
            Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Import, context.GameRoot))).Status);
        }
        finally { CultureInfo.CurrentUICulture = original; }
        var record = context.Installed.Find("test-offer")!;
        Assert.Equal((installed == "en" ? "en_US" : "fr_FR", false), (record.Locale, record.NeedsRepair));
    }

    private static async Task WriteOutdatedGame(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "__Installer"));
        await File.WriteAllTextAsync(Path.Combine(root, "__Installer", "installerdata.xml"), EaTestContext.Manifest);
        await File.WriteAllTextAsync(Path.Combine(root, "game.exe"), "an older build");
    }

    [Fact]
    public async Task An_outdated_import_can_be_repaired()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await WriteOutdatedGame(context.GameRoot);
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Import, context.GameRoot))).Status);
        Assert.True(context.Installed.Find("test-offer")!.NeedsRepair);
        Assert.Equal("an older build", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "game.exe")));

        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Repair, ""))).Status);
        Assert.Equal("synthetic game data", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "game.exe")));
        Assert.False(context.Installed.Find("test-offer")!.NeedsRepair);
    }

    [Fact]
    public async Task A_cancelled_import_leaves_no_record_and_can_be_started_again()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await WriteOutdatedGame(context.GameRoot);
        void Cancel(OperationSnapshot snapshot)
        {
            if (snapshot.Phase == OperationPhase.Verifying && snapshot.IsActive) context.Installer.CancelInstall(EaTestContext.App);
        }
        context.Installer.OperationUpdated += Cancel;
        Assert.Equal(ActionStatus.Cancelled, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Import, context.GameRoot))).Status);
        context.Installer.OperationUpdated -= Cancel;
        Assert.Null(context.Installed.Find("test-offer"));
        Assert.True(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Import, context.GameRoot))).Status);
    }

    [Fact]
    public async Task A_trial_installation_is_found_until_its_folder_is_recorded()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await WriteOutdatedGame(context.GameRoot);
        context.InstallPlatform.InstallFolders = [context.GameRoot];
        Directory.CreateDirectory(Path.Combine(context.ProviderRoot, "library"));
        await EaCatalogTests.WriteCache(context, new EaCatalogSnapshot("test-user", DateTimeOffset.UtcNow,
            [EaTestContext.Offer with { ContentId = EaTestContext.Offer.ContentId + "_oa" }]));
        Assert.Equal(EaTestContext.App, Assert.Single(await context.Installer.DiscoverImportCandidates()).AppName);

        await context.Installed.SaveAsync(new EaInstalledGame
        { OfferId = "full-game", InstallPath = context.GameRoot, ManifestPath = "__Installer/installerdata.xml", Locale = "en_US" }, CancellationToken.None);
        Assert.Empty(await context.Installer.DiscoverImportCandidates());
    }

    [Fact]
    public async Task An_interrupted_operation_is_restored_after_a_late_sign_in()
    {
        await using var context = new EaTestContext();
        Directory.CreateDirectory(context.ProviderRoot);
        await File.WriteAllTextAsync(Path.Combine(context.ProviderRoot, "pending.json"), JsonSerializer.Serialize(
            new EaInstallManager.PendingOperation("test-user", EaTestContext.App, ActionType.Install, context.GameRoot, null, ["en_US"], false, false),
            EaJsonContext.Default.PendingOperation));
        await context.Installer.LoadPendingInstalls();
        Assert.Null(context.Installer.GetActiveOperationForGame(EaTestContext.App));
        await context.Connect();
        await context.Installer.LoadPendingInstalls();
        Assert.Equal(ActionStatus.Paused, context.Installer.GetActiveOperationForGame(EaTestContext.App)!.Status);
    }

    [Fact]
    public async Task A_running_game_refuses_new_operations_with_a_reason_but_keeps_an_interrupted_one()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.IsRunning = _ => true;
        var errors = new ConcurrentQueue<OperationSnapshot>();
        context.Installer.OperationError += errors.Enqueue;
        Assert.False(context.Installer.TryAddToQueue(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot)));
        Assert.Equal(("ea_game_running", UiStrings.EaGameRunning), (Assert.Single(errors).Failure!.Code, Assert.Single(errors).Failure!.Message));

        await File.WriteAllTextAsync(Path.Combine(context.ProviderRoot, "pending.json"), JsonSerializer.Serialize(
            new EaInstallManager.PendingOperation("test-user", EaTestContext.App, ActionType.Install, context.GameRoot, null, ["en_US"], false, false),
            EaJsonContext.Default.PendingOperation));
        var finished = new TaskCompletionSource<OperationSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Installer.OperationUpdated += snapshot => { if (!snapshot.IsActive) finished.TrySetResult(snapshot); };
        await context.Installer.LoadPendingInstalls();
        Assert.Equal(ActionStatus.Paused, context.Installer.GetActiveOperationForGame(EaTestContext.App)!.Status);
        while (context.Installer.CurrentInstall is null) await Task.Delay(10);
        context.Installer.ResumeInstall();
        Assert.Equal("ea_game_running", (await finished.Task.WaitAsync(TimeSpan.FromSeconds(5))).Failure!.Code);
    }

    [Fact]
    public async Task Update_removes_obsolete_owned_files_and_move_updates_the_record()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        context.Package = EaTestContext.Zip(new Dictionary<string, byte[]>
        {
            ["__Installer/installerdata.xml"] = Encoding.UTF8.GetBytes(EaTestContext.Manifest),
            ["game.exe"] = Encoding.UTF8.GetBytes("updated"),
            ["new.bin"] = [42]
        });
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Update, ""))).Status);
        Assert.False(File.Exists(Path.Combine(context.GameRoot, "unassigned.bin")));
        Assert.Equal("updated", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "game.exe")));
        var destination = Path.Combine(context.Root, "moved");
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Move, "") { MoveLocation = destination })).Status);
        Assert.False(Directory.Exists(context.GameRoot));
        Assert.Equal(destination, context.Installed.Find("test-offer")!.InstallPath);
        Assert.False(context.Installed.Find("test-offer")!.SetupPending);
    }

    [Fact]
    public async Task Updates_can_replace_owned_files_with_directories_and_directories_with_files()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.Package = Package(("data", "old file"), ("logs/old.bin", "old child"));
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var old = context.Installed.Find("test-offer")!;
        await context.Installed.SaveAsync(old with { InstalledAt = DateTimeOffset.UtcNow.AddDays(-1) }, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(context.GameRoot, "save.dat"), "player save");
        context.Package = Package(("data/new.bin", "new child"), ("data/second.bin", "second child"), ("logs", "new file"));
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Update, ""))).Status);
        Assert.Equal("new child", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "data", "new.bin")));
        Assert.Equal("second child", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "data", "second.bin")));
        Assert.Equal("new file", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "logs")));
        Assert.True(context.Installed.Find("test-offer")!.InstalledAt >= old.InstalledAt);
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.Equal("player save", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "save.dat")));
    }

    [Fact]
    public async Task Directory_replacement_refuses_to_remove_unowned_children()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.Package = Package(("data/old.bin", "old child"));
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var save = Path.Combine(context.GameRoot, "data", "save.dat");
        await File.WriteAllTextAsync(save, "player save");
        context.Package = Package(("data", "replacement"));
        Assert.Equal(ActionStatus.Failed, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Update, ""))).Status);
        Assert.Equal("player save", await File.ReadAllTextAsync(save));
        Assert.Equal("old child", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "data", "old.bin")));
        Assert.False(context.Installed.Find("test-offer")!.NeedsRepair);
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.Equal("player save", await File.ReadAllTextAsync(save));
    }

    [Fact]
    public async Task Newly_added_package_paths_cannot_overwrite_unowned_files()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.Package = Package();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        var save = Path.Combine(context.GameRoot, "save.dat");
        await File.WriteAllTextAsync(save, "player save");
        context.Package = Package(("save.dat", "player save"));
        var result = await context.Run(new InstallItem(EaTestContext.App, ActionType.Update, ""));
        Assert.Equal(ActionStatus.Failed, result.Status);
        Assert.Equal("ea_file_conflict", result.Failure!.Code);
        Assert.Contains("save.dat", result.Failure.Message);
        Assert.Equal("player save", await File.ReadAllTextAsync(save));
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.Equal("player save", await File.ReadAllTextAsync(save));
    }

    [Fact]
    public async Task Cancelled_topology_updates_remain_uninstallable_without_deleting_unowned_files()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.Package = Package(("data", "old file"), ("later.bin", "old later"));
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        await File.WriteAllTextAsync(Path.Combine(context.GameRoot, "save.dat"), "player save");
        context.Package = Package(("data/new.bin", "new child"), ("later.bin", "not installed"));
        void CancelAfterTransition(OperationSnapshot snapshot)
        {
            if (snapshot.Action == ActionType.Update && snapshot.Phase == OperationPhase.Verifying &&
                File.Exists(Path.Combine(context.GameRoot, "data", "new.bin")))
                context.Installer.CancelInstall(EaTestContext.App);
        }
        context.Installer.OperationUpdated += CancelAfterTransition;
        Assert.Equal(ActionStatus.Cancelled, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Update, ""))).Status);
        context.Installer.OperationUpdated -= CancelAfterTransition;
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.False(Directory.Exists(Path.Combine(context.GameRoot, "data")));
        Assert.Equal("player save", await File.ReadAllTextAsync(Path.Combine(context.GameRoot, "save.dat")));
    }

    [Fact]
    public async Task A_failed_install_does_not_claim_unwritten_files_as_owned()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.Package = Package(("owned.bin", "installed"), ("later.bin", "expected"));
        var owned = Path.Combine(context.GameRoot, "owned.bin");
        var later = Path.Combine(context.GameRoot, "later.bin");
        context.Package[context.Package.AsSpan().IndexOf("expected"u8)] ^= 1;
        Assert.Equal(ActionStatus.Failed, (await context.Run(
            new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        Assert.Equal("installed", await File.ReadAllTextAsync(owned));
        var restored = new EaInstalledStore(context.ProviderRoot);
        await restored.LoadAsync();
        Assert.False(restored.Find("test-offer")!.Files.Single(file => file.Path == "later.bin").IsOwned);
        await File.WriteAllTextAsync(later, "user file");
        Assert.Equal(ActionStatus.Success, (await context.Run(
            new InstallItem(EaTestContext.App, ActionType.Uninstall, ""))).Status);
        Assert.False(File.Exists(owned));
        Assert.Equal("user file", await File.ReadAllTextAsync(later));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_a_first_install_removes_the_game_but_not_unrelated_files(bool hasUserFile)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var save = Path.Combine(context.GameRoot, "save.dat");
        CancelDuringSetup(context, () =>
        {
            Assert.True(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
            if (hasUserFile) File.WriteAllText(save, "player save");
        });
        Assert.Equal(ActionStatus.Cancelled, (await context.Run(
            new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        Assert.Null(context.Installed.Find("test-offer"));
        Assert.False(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
        Assert.Equal(hasUserFile, Directory.Exists(context.GameRoot));
        if (hasUserFile) Assert.Equal("player save", await File.ReadAllTextAsync(save));
    }

    [Fact]
    public async Task Cancelling_an_install_restored_after_a_restart_removes_its_partial_files()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.InstallPlatform.OnSetup = () => throw new IOException("synthetic interruption");
        Assert.Equal(ActionStatus.Failed, (await context.Run(
            new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        Assert.NotNull(context.Installed.Find("test-offer"));
        await context.Installer.StopProcessing();
        var pending = new EaInstallManager.PendingOperation("test-user", EaTestContext.App, ActionType.Install,
            context.GameRoot, null, null, false, false);
        await File.WriteAllTextAsync(Path.Combine(context.ProviderRoot, "pending.json"),
            JsonSerializer.Serialize(pending, EaJsonContext.Default.PendingOperation));
        await using var restored = context.CreateInstaller();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ActionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        restored.OperationUpdated += snapshot =>
        {
            if (snapshot.Status == ActionStatus.Paused && restored.CurrentInstall is not null) paused.TrySetResult();
            if (!snapshot.IsActive) completed.TrySetResult(snapshot.Status);
        };
        await restored.LoadPendingInstalls();
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        restored.CancelInstall(EaTestContext.App);
        Assert.Equal(ActionStatus.Cancelled, await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(context.Installed.Find("test-offer"));
        Assert.False(Directory.Exists(context.GameRoot));
    }

    [Fact]
    public async Task Cancelling_a_repair_keeps_the_installed_game()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(
            new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        CancelDuringSetup(context);
        Assert.Equal(ActionStatus.Cancelled, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Repair, ""))).Status);
        Assert.NotNull(context.Installed.Find("test-offer"));
        Assert.True(File.Exists(Path.Combine(context.GameRoot, "game.exe")));
    }

    [Fact]
    public async Task Transfer_rates_are_sampled_once_a_second()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        // Larger than one download block, so part of it is still fetched after the archive listing was read.
        var package = context.Package = Package(("large.bin", new string('x', 3 * 1024 * 1024)));
        var delayed = false;
        OperationSnapshot? last = null;
        context.CdnResponse = request =>
        {
            if (!delayed && context.Installer.CurrentInstall?.Phase == OperationPhase.Transferring)
            {
                delayed = true;
                SpinWait.SpinUntil(() => Volatile.Read(ref last)?.TransferHistory?.Count >= 2, TimeSpan.FromSeconds(12));
            }
            return EaTestContext.Range(request, package);
        };
        context.Installer.TransferRatesUpdated += snapshot => Volatile.Write(ref last, snapshot);
        Assert.Equal(ActionStatus.Success, (await context.Run(
            new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        Assert.True(delayed);
        var samples = last!.TransferHistory!;
        // One more than the seconds counted allows for a late timer; sampling with the progress updates would give several times that.
        Assert.InRange(samples.Count, 2, samples[^1].Seconds + 2);
    }

    private static void CancelDuringSetup(EaTestContext context, Action? beforeCancel = null) =>
        context.InstallPlatform.OnSetup = () =>
        {
            beforeCancel?.Invoke();
            context.Installer.CancelInstall(EaTestContext.App);
            return Task.FromCanceled(new CancellationToken(canceled: true));
        };

    [Fact]
    public async Task Older_install_records_default_to_owned_files()
    {
        await using var context = new EaTestContext();
        Directory.CreateDirectory(context.ProviderRoot);
        var legacy = new[]
        {
            new
            {
                OfferId = "offer", InstallPath = context.GameRoot, ManifestPath = "__Installer/installerdata.xml",
                Locale = "en_US", Files = new[] { new { Path = "game.exe", Size = 12L, Crc32 = 42u } }
            }
        };
        await File.WriteAllTextAsync(Path.Combine(context.ProviderRoot, "installed.json"), JsonSerializer.Serialize(legacy));
        await context.Installed.LoadAsync();
        Assert.True(Assert.Single(context.Installed.Find("offer")!.Files).IsOwned);
    }

    [Fact]
    public async Task Shutdown_during_successful_setup_does_not_restore_a_completed_operation()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.InstallPlatform.OnSetup = () =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        var installing = context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = context.Installer.StopProcessing();
        release.TrySetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ActionStatus.Success, (await installing).Status);
        Assert.False(File.Exists(Path.Combine(context.ProviderRoot, "pending.json")));
        Assert.False(context.Installed.Find("test-offer")!.SetupPending);
    }

    [Fact]
    public async Task Interrupted_move_resumes_setup_at_the_recorded_destination_without_moving_again()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        await context.Installer.StopProcessing();
        var moved = Path.Combine(context.Root, "moved");
        Directory.Move(context.GameRoot, moved);
        await context.Installed.SaveAsync(context.Installed.Find("test-offer")! with
        {
            InstallPath = moved,
            SetupPending = true
        }, CancellationToken.None);
        var pending = new EaInstallManager.PendingOperation("test-user", EaTestContext.App, ActionType.Move,
            context.GameRoot, moved, null, false, false);
        await File.WriteAllTextAsync(Path.Combine(context.ProviderRoot, "pending.json"),
            System.Text.Json.JsonSerializer.Serialize(pending, EaJsonContext.Default.PendingOperation));
        await using var restored = context.CreateInstaller();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ActionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        restored.OperationUpdated += snapshot =>
        {
            if (snapshot.Status == ActionStatus.Paused && restored.CurrentInstall is not null) paused.TrySetResult();
            if (!snapshot.IsActive) completed.TrySetResult(snapshot.Status);
        };
        await restored.LoadPendingInstalls();
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        restored.ResumeInstall();
        Assert.Equal(ActionStatus.Success, await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(moved, context.Installed.Find("test-offer")!.InstallPath);
        Assert.False(context.Installed.Find("test-offer")!.SetupPending);
        Assert.Equal(2, context.InstallPlatform.Setups);
    }

    private static byte[] Package(params (string Path, string Contents)[] files)
    {
        var entries = new Dictionary<string, byte[]>
        {
            ["__Installer/installerdata.xml"] = Encoding.UTF8.GetBytes(EaTestContext.Manifest),
            ["game.exe"] = Encoding.UTF8.GetBytes("synthetic game data")
        };
        foreach (var (path, contents) in files) entries[path] = Encoding.UTF8.GetBytes(contents);
        return EaTestContext.Zip(entries);
    }

    [Fact]
    public async Task An_offer_EA_no_longer_delivers_says_so_instead_of_blaming_the_package()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.DownloadRefused = true;
        var dialog = await Assert.ThrowsAnyAsync<Exception>(() => context.Installer.GetInstallLanguages(EaTestContext.App));
        Assert.Equal("ea_not_downloadable", OperationFailureClassifier.Classify(dialog).Code);
        var install = await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot));
        Assert.Equal((ActionStatus.Failed, "ea_not_downloadable"), (install.Status, install.Failure?.Code));
    }

    [Fact]
    public async Task Paused_work_cancels_without_being_reported_as_an_active_terminal_operation()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var paused = false;
        var terminalWasActive = false;
        context.Installer.OperationUpdated += snapshot =>
        {
            if (!paused && snapshot.Phase == OperationPhase.Transferring)
            {
                paused = true;
                context.Installer.PauseInstall();
                context.Installer.CancelInstall(EaTestContext.App);
            }
            if (!snapshot.IsActive)
                terminalWasActive |= context.Installer.GetActiveOperationForGame(EaTestContext.App) is not null;
        };
        Assert.Equal(ActionStatus.Cancelled, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        Assert.True(paused);
        Assert.False(terminalWasActive);
        Assert.Null(context.Installed.Find("test-offer"));
        Assert.False(Directory.Exists(context.GameRoot));
    }

    [Fact]
    public async Task Throwing_progress_observers_cannot_strand_the_queue_or_skip_setup()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        context.Installer.InstallProgressUpdate += _ => throw new InvalidOperationException("observer");
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        Assert.False(context.Installed.Find("test-offer")!.SetupPending);
    }

    [Fact]
    public async Task A_move_cannot_relocate_another_recorded_installation()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        Assert.Equal(ActionStatus.Success, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Install, context.GameRoot))).Status);
        await context.Installed.SaveAsync(new EaInstalledGame
        {
            OfferId = "other",
            InstallPath = Path.Combine(context.GameRoot, "nested"),
            ManifestPath = "__Installer/installerdata.xml",
            Locale = "en_US"
        }, CancellationToken.None);
        var destination = Path.Combine(context.Root, "moved");
        Assert.Equal(ActionStatus.Failed, (await context.Run(new InstallItem(EaTestContext.App, ActionType.Move, "") { MoveLocation = destination })).Status);
        Assert.True(Directory.Exists(context.GameRoot));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Restored_operations_wait_for_resume_before_modifying_the_installation()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var pending = new EaInstallManager.PendingOperation("test-user", EaTestContext.App, ActionType.Install,
            context.GameRoot, null, ["en_US"], false, false);
        await File.WriteAllTextAsync(Path.Combine(context.ProviderRoot, "pending.json"),
            System.Text.Json.JsonSerializer.Serialize(pending, EaJsonContext.Default.PendingOperation));
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource<ActionStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Installer.OperationUpdated += snapshot =>
        {
            if (snapshot.Status == ActionStatus.Paused && context.Installer.CurrentInstall is not null) paused.TrySetResult();
            if (!snapshot.IsActive) completed.TrySetResult(snapshot.Status);
        };
        await context.Installer.LoadPendingInstalls();
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, context.RangeRequests);
        Assert.False(Directory.Exists(context.GameRoot));
        context.Installer.ResumeInstall();
        Assert.Equal(ActionStatus.Success, await completed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
