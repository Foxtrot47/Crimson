using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Crimson.Models;
using Crimson.Providers.Ea;

namespace Crimson.Tests.Ea;

public sealed class EaWindowsTests
{
    [Fact]
    public void The_access_drm_hash_matches_the_library_that_checks_it()
    {
        var inputs = new EaMachineInputs("Board Co", "B-1", "Bios Co", "", 1, "", "GenuineIntel", 1, 1, "CPU", "disk", []);
        // SHA-1 of "Board Co;B-1;PC;Bios Co;;20240102030405.000000+060;00330-1;", each byte in hexadecimal without padding.
        Assert.Equal("3d65a19a8ec418b43119866ce6146abc375244",
            EaMachineProbe.AccessDrmHash(inputs, "PC", "20240102030405.000000+060", "00330-1"));
        Assert.Throws<IOException>(() => EaMachineProbe.AccessDrmHash(inputs, "PC", "", "00330-1"));
        // The early Origin library hashes the same text as UTF-8.
        Assert.Equal("a41ea3af583a524a23e5a456daf995cec4a841",
            EaMachineProbe.OriginAccessHash(inputs, "P\u00C7", "20240102030405.000000+060", "00330-1"));
        Assert.Throws<IOException>(() => EaMachineProbe.OriginAccessHash(inputs, "PC", "", "00330-1"));
    }

    [Theory]
    [InlineData("CN=Electronic Arts, OU=Synthetic, O=Electronic Arts, L=Redwood City, C=US", true)]
    [InlineData("CN=\"Electronic Arts, Inc.\", OU=EAC, O=\"Electronic Arts, Inc.\", C=US", true)]
    [InlineData("CN=Electronic Arts, O=Electronic Arts Impostor LLC, C=US", false)]
    [InlineData("CN=\"O=Electronic Arts\", O=Someone Else, C=US", false)]
    [InlineData("CN=Electronic Arts, C=US", false)]
    public void Only_EAs_own_organization_may_sign_the_setup_program(string subject, bool trusted) =>
        Assert.Equal(trusted, EaInstallPlatform.IsEa(new X500DistinguishedName(subject)));

    [Theory]
    [InlineData(ActionType.Install)]
    [InlineData(ActionType.Repair)]
    [InlineData(ActionType.Update)]
    public void Setup_installs_PunkBuster_when_the_package_offers_it(ActionType action)
    {
        var manifest = EaManifest.Parse("""
            <game gameVersion="1.6.0.1" manifestVersion="2.1">
              <contentIDs><contentID>71067</contentID></contentIDs>
              <metadata>
                <localeInfo locale="en_US"><optinstall optFlag="-Opt:InstallPB" /></localeInfo>
                <localeInfo locale="fr_FR"><optinstall optFlag="-Opt:InstallPB" /></localeInfo>
              </metadata>
              <executable><filePath>/__Installer/touchup.exe</filePath><parameters>install -locale {locale} -installPath "{installLocation}"</parameters></executable>
            </game>
            """);
        var installed = new EaInstalledGame { OfferId = "bf3", InstallPath = @"E:\Games\BF3", ManifestPath = "installerdata.xml", Locale = "en_US" };
        Assert.Equal("""install -locale en_US -installPath "E:\Games\BF3" -Opt:InstallPB""", EaInstallPlatform.TouchupArguments(manifest, installed, action));
    }

    [Fact]
    public void Setup_accepts_a_folder_with_braces_but_no_unknown_variable()
    {
        static EaManifest Manifest(string parameters) => EaManifest.Parse($"""
            <game gameVersion="1.0"><metadata /><executable><filePath>/Touchup.exe</filePath><parameters>{parameters}</parameters></executable></game>
            """);
        var installed = new EaInstalledGame { OfferId = "game", InstallPath = @"E:\{Games}\BF3", ManifestPath = "installerdata.xml", Locale = "en_US" };
        Assert.Equal("""install -installPath "E:\{Games}\BF3" """.TrimEnd(),
            EaInstallPlatform.TouchupArguments(Manifest("""install -installPath "{installLocation}" """), installed, ActionType.Install).TrimEnd());
        Assert.Throws<InvalidDataException>(() => EaInstallPlatform.TouchupArguments(Manifest("install {unknown}"), installed, ActionType.Install));
    }

    [Theory]
    [InlineData("-1073741819", true)]
    [InlineData("0", false)]
    public async Task A_crash_while_joining_is_told_apart_from_a_normal_exit(string exitCode, bool crashed)
    {
        var folder = Directory.CreateTempSubdirectory("crimson-ea-game-");
        try
        {
            var name = "crimson-fake-game-" + Guid.NewGuid().ToString("N");
            var game = Path.Combine(folder.FullName, name + ".exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), game);
            var appeared = new TaskCompletionSource();
            var watch = EaSessionHost.WatchAsync([name], new EaProcessOwnership(folder.FullName), Task.CompletedTask, appeared);
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(game, $"/c ping -n 3 127.0.0.1 >nul & exit {exitCode}")
            { UseShellExecute = false, CreateNoWindow = true })!;
            await appeared.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(crashed, (await watch.WaitAsync(TimeSpan.FromSeconds(60))).CrashedEarly);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_session_ends_with_the_game_even_if_something_it_started_lives_on()
    {
        var folder = Directory.CreateTempSubdirectory("crimson-ea-game-");
        try
        {
            var name = "crimson-fake-game-" + Guid.NewGuid().ToString("N");
            var game = Path.Combine(folder.FullName, name + ".exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), game);
            var treeStillRunning = new TaskCompletionSource().Task;
            var watch = EaSessionHost.WatchAsync([name], new EaProcessOwnership(folder.FullName), treeStillRunning, new TaskCompletionSource());
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(game, "/c ping -n 3 127.0.0.1 >nul")
            { UseShellExecute = false, CreateNoWindow = true })!;
            await watch.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_launcher_may_hand_over_to_any_program_of_an_unlisted_game()
    {
        var folder = Directory.CreateTempSubdirectory("crimson-ea-game-");
        try
        {
            var game = Path.Combine(folder.FullName, "crimson-fake-game-" + Guid.NewGuid().ToString("N") + ".exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), game);
            System.Diagnostics.Process Start() => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(game, "/c ping -n 3 127.0.0.1 >nul")
            { UseShellExecute = false, CreateNoWindow = true })!;
            using var launcher = Start();
            var watch = EaSessionHost.WatchAsync([], new EaProcessOwnership(folder.FullName), Task.CompletedTask, new TaskCompletionSource(),
                handOff: TimeSpan.FromSeconds(9));
            await launcher.WaitForExitAsync();
            // Longer than the pause that ends the session of a game that has been running for a while.
            await Task.Delay(TimeSpan.FromSeconds(6));
            Assert.False(watch.IsCompleted);
            using var started = Start();
            await started.WaitForExitAsync();
            await watch.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("refused:NFS18-PC-Client", "NFS18-PC-Client")]
    [InlineData("refused:", null)]
    [InlineData("started", null)]
    [InlineData(null, null)]
    public void A_refused_sign_in_is_not_taken_for_a_result(string? status, string? client)
    {
        Assert.Equal(client is not null, EaHostStatus.TryParseRefused(status, out var parsed));
        Assert.Equal(client ?? "", parsed);
    }

    [Theory]
    [InlineData("NFS18-PC-Client", true)]
    [InlineData("name\nfinished", false)]
    [InlineData("", false)]
    public void Only_plain_client_names_reach_the_status_line(string name, bool plain) => Assert.Equal(plain, EaHostStatus.IsClientName(name));

    [Theory]
    [InlineData(119, true)]
    [InlineData(121, false)]
    public void A_crash_in_a_running_match_does_not_blame_the_server(int seconds, bool joining) =>
        Assert.Equal(joining, new EaSessionHost.EaGameExit(unchecked((int)0xC0000005), TimeSpan.FromSeconds(seconds)).CrashedEarly);

    [Theory]
    [InlineData(@"""{0}\EAInstaller\Battlefield 3\Cleanup.exe"" uninstall_game -autologging", true)]
    [InlineData(@"""{0}\EAInstaller\Battlefield 3\Cleanup.exe"" uninstall_game -locale ""en_US""", true)]
    [InlineData(@"""{0}\EAInstaller\..\Other\Cleanup.exe"" uninstall_game -autologging", false)]
    [InlineData(@"""{0}\EAInstaller\Battlefield 3\Other.exe"" uninstall_game -autologging", false)]
    [InlineData(@"""{0}\EAInstaller\Battlefield 3\Cleanup.exe"" install", false)]
    [InlineData(@"""C:\Games\EAInstaller\Battlefield 3\Cleanup.exe"" uninstall_game -autologging", false)]
    [InlineData(@"C:\WINDOWS\system32\pbsvc.exe -u", false)]
    [InlineData(null, false)]
    public void Only_EAs_cleanup_in_its_protected_folder_is_run(string? command, bool trusted)
    {
        foreach (var folder in new[] { Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86 })
        {
            var common = Environment.GetFolderPath(folder);
            Assert.Equal(trusted ? Path.Combine(common, "EAInstaller", "Battlefield 3", "Cleanup.exe") : null,
                EaInstallPlatform.CleanupProgram(command?.Replace("{0}", common, StringComparison.Ordinal), "uninstall_game"));
        }
    }

    [Fact]
    public void An_add_on_uninstaller_is_run_only_to_remove_the_add_on()
    {
        var program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86), @"EAInstaller\Battlefield 4\Xpack5\Cleanup.exe");
        var command = $"\"{program}\" uninstall_pdlc -autologging";
        Assert.Equal(program, EaInstallPlatform.CleanupProgram(command, "uninstall_pdlc"));
        Assert.Null(EaInstallPlatform.CleanupProgram(command, "uninstall_game"));
    }

    [Fact]
    public async Task Setup_without_EAs_signature_never_runs_but_only_a_game_needs_it()
    {
        var root = Directory.CreateTempSubdirectory("crimson ea setup ");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "Touchup.exe"), "not EA's setup");
            var manifest = EaManifest.Parse("""
                <game gameVersion="1.0.0.0"><metadata /><executable><filePath>/Touchup.exe</filePath></executable></game>
                """);
            var game = new EaInstalledGame { OfferId = "game", InstallPath = root.FullName, ManifestPath = "installerdata.xml", Locale = "en_US" };
            var platform = new EaInstallPlatform(null!, Serilog.Core.Logger.None);
            await Assert.ThrowsAsync<InvalidDataException>(() => platform.RunTouchupAsync(manifest, game, ActionType.Install, CancellationToken.None));
            await platform.RunTouchupAsync(manifest, game with { OfferId = "addon", BaseOfferId = "game" }, ActionType.Install, CancellationToken.None);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Unlocking_EAs_setup_folder_makes_its_files_removable_again()
    {
        var game = Directory.CreateTempSubdirectory("crimson ea game ");
        try
        {
            var setup = game.CreateSubdirectory("__Installer");
            var file = new FileInfo(Path.Combine(setup.CreateSubdirectory("vc").FullName, "setup.exe"));
            await File.WriteAllTextAsync(file.FullName, "setup");
            // What EA's setup does: no inheritance, and users may only read.
            var access = new DirectorySecurity();
            access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            setup.SetAccessControl(access);
            Assert.Throws<UnauthorizedAccessException>(file.Delete);

            using var unlock = System.Diagnostics.Process.Start(EaInstallPlatform.UnlockCommand(setup.FullName))!;
            await unlock.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, unlock.ExitCode);
            file.Delete();
            setup.Delete(recursive: true);
        }
        finally { game.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_link_in_EAs_setup_folder_is_never_followed_out_of_the_game()
    {
        var game = Directory.CreateTempSubdirectory("crimson ea game ");
        var outside = Directory.CreateTempSubdirectory("crimson-ea-outside-");
        try
        {
            var setup = game.CreateSubdirectory("__Installer");
            var link = Path.Combine(setup.CreateSubdirectory("vc").FullName, "link");
            using var create = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                $"/c mklink /J \"{link}\" \"{outside.FullName}\"") { UseShellExecute = false, CreateNoWindow = true })!;
            await create.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(Directory.Exists(link));

            Assert.Throws<InvalidDataException>(() => EaInstallPlatform.UnlockCommand(setup.FullName));
            Directory.Delete(link);
        }
        finally
        {
            game.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Signature_checks_work_when_Crimson_was_started_from_another_PowerShell_version()
    {
        var modules = Directory.CreateTempSubdirectory("crimson-ea-modules-");
        var inherited = Environment.GetEnvironmentVariable("PSModulePath");
        try
        {
            var module = modules.CreateSubdirectory("Microsoft.PowerShell.Security");
            await File.WriteAllTextAsync(Path.Combine(module.FullName, "Microsoft.PowerShell.Security.psd1"),
                "@{ ModuleVersion = '7.0.0.0'; PowerShellVersion = '7.0'; CmdletsToExport = 'Get-AuthenticodeSignature' }");
            Environment.SetEnvironmentVariable("PSModulePath", modules.FullName + Path.PathSeparator + inherited);

            var status = await EaWindows.PowerShellAsync(
                "$ErrorActionPreference = 'Stop'; (Get-AuthenticodeSignature -LiteralPath $env:CRIMSON_EA_FILE).Status",
                CancellationToken.None, Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"));

            Assert.Equal("Valid", status);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", inherited);
            modules.Delete(recursive: true);
        }
    }
}
