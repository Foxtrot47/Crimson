using Crimson.Models;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaDetectionTests
{
    // The libraries of the games Crimson has started, and the edges of the EA app's own table.
    [Theory]
    [InlineData("3.2.4.6", EaMachineBinding.AccessDrm)] // Battlefield 3
    [InlineData("4.5.0.4", EaMachineBinding.OriginAccess)] // Need for Speed Rivals
    [InlineData("4.6.9.0", EaMachineBinding.OriginAccess)]
    [InlineData("4.7.0.0", null)]
    [InlineData("4.7.5.9", null)]
    [InlineData("4.7.6.0", EaMachineBinding.Legacy)]
    [InlineData("4.10.0.680", EaMachineBinding.Legacy)] // Medal of Honor: Pacific Assault
    [InlineData("4.11.5.64", EaMachineBinding.Legacy)] // Need for Speed Payback
    [InlineData("5.0.1.35", EaMachineBinding.Fingerprint)]
    [InlineData("5.2.19.133", EaMachineBinding.Fingerprint)] // Battle for Neighborville
    [InlineData("2.0.0.0", null)]
    public void The_activation_library_version_decides_the_machine_hash(string version, EaMachineBinding? binding)
    {
        var parsed = EaActivationLibrary.ReadVersion(Library(version));
        Assert.Equal(Version.Parse(version), parsed);
        Assert.Equal(binding, EaActivationLibrary.BindingOf(parsed!));
    }

    [Fact]
    public void A_library_without_a_version_is_not_guessed()
    {
        Assert.Null(EaActivationLibrary.ReadVersion([1, 2, 3]));
        Assert.Null(EaActivationLibrary.ReadVersion(Library("5.2.0.0").AsSpan(0, 14)));
    }

    [Theory]
    [InlineData("game.exe", "Core/Activation.dll", true)]
    [InlineData("Bin/Win64/game.exe", "Bin/Win64/Core/Activation.dll", true)]
    [InlineData("Bin/Win64/game.exe", "Core/Activation.dll", true)]
    [InlineData("game.exe", null, false)]
    public async Task An_unlisted_game_can_be_played_when_its_activation_library_is_known(string executable, string? library, bool playable)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var catalog = await Unlisted(context, "555_oa");
        var installed = await Install(context, executable, library);
        var ea = new EaLibrary(context.Auth, catalog, context.Installed, new Runtime(), Serilog.Core.Logger.None);
        await ea.GetLibraryData();

        Assert.Equal(playable, ea.GetGameInfo(EaTestContext.App)!.CanLaunch);
        Assert.Contains(playable ? "It might not start" : "can't start", ea.GetGameDetails(EaTestContext.App)!.LaunchNotice);
        if (!playable) return;
        var plan = EaLaunch.Resolve(catalog.Snapshot!.Offers[0], installed);
        Assert.Equal(Path.GetFullPath(Path.Combine(context.GameRoot, executable)), Path.GetFullPath(plan.Executable));
        Assert.Equal("-locale fr_FR", plan.Arguments);
        Assert.Equal(EaMachineBinding.Fingerprint, plan.Title.MachineBinding);
        // The game looks for a license under its package's ID, while EA licenses the ID the account owns.
        Assert.Equal(("555", "555_oa"), (plan.Title.ContentId, plan.Title.LicensedContentId));
    }

    [Fact]
    public async Task An_update_that_replaces_the_installation_is_looked_at_again()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var catalog = await Unlisted(context, "555");
        await Install(context, "game.exe", null);
        var ea = new EaLibrary(context.Auth, catalog, context.Installed, new Runtime(), Serilog.Core.Logger.None);
        await ea.GetLibraryData();
        Assert.False(ea.GetGameInfo(EaTestContext.App)!.CanLaunch);
        await Install(context, "game.exe", "Core/Activation.dll");
        Assert.True(ea.GetGameInfo(EaTestContext.App)!.CanLaunch);
    }

    private static async Task<EaCatalog> Unlisted(EaTestContext context, string contentId)
    {
        var cached = await context.Catalog.GetAsync();
        await EaCatalogTests.WriteCache(context, cached with { Offers = [cached.Offers[0] with { ContentId = contentId }] });
        var catalog = new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector);
        await catalog.GetAsync();
        return catalog;
    }

    private static async Task<EaInstalledGame> Install(EaTestContext context, string executable, string? library)
    {
        void Write(string path, byte[] content)
        {
            var file = Path.Combine(context.GameRoot, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, content);
        }
        Write("__Installer/installerdata.xml", System.Text.Encoding.UTF8.GetBytes(EaTestContext.Manifest
            .Replace("<contentID>1019521</contentID>", "<contentID>555</contentID>")
            .Replace("<filePath>game.exe</filePath>", $"<filePath>[HKEY_LOCAL_MACHINE\\SOFTWARE\\Test\\Install Dir]{executable}</filePath><parameters>-locale {{locale}}</parameters>")));
        Write(executable, []);
        if (library is not null) Write(library, Library("5.2.19.133"));
        var installed = new EaInstalledGame
        { OfferId = "test-offer", InstallPath = context.GameRoot, ManifestPath = "__Installer/installerdata.xml", Locale = "fr_FR", Version = "1.0" };
        await context.Installed.SaveAsync(installed, default);
        return installed;
    }

    /// <summary>A file with nothing but the fixed version block that every Windows library carries.</summary>
    private static byte[] Library(string version)
    {
        var parts = Version.Parse(version);
        return [1, 2, 3, .. BitConverter.GetBytes(0xFEEF04BD), .. BitConverter.GetBytes(0x00010000),
            .. BitConverter.GetBytes((parts.Major << 16) | parts.Minor), .. BitConverter.GetBytes((parts.Build << 16) | parts.Revision), 4, 5];
    }

    private sealed class Runtime : IEaRuntime
    {
        public Task<IEaRunningGame> StartAsync(EaSession session, EaOffer offer, EaInstalledGame installed, string? battlelogArguments, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
