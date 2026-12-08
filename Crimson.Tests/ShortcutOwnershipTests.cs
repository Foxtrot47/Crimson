using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Serilog;

namespace Crimson.Tests;

public sealed class ShortcutOwnershipTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"crimson-shortcut-ownership-{Guid.NewGuid():N}");
    private readonly HttpClient _http = new();
    private readonly Serilog.Core.Logger _logger = new LoggerConfiguration().CreateLogger();

    [Fact]
    public void LegacyUnqualifiedEpicShortcutArgumentsAreOwned()
    {
        var qualified = new GameId("epic", "TestGame").ToString();
        Assert.True(GameShortcutManager.MatchesOwnedArguments(
            GameLaunchRequest.CreateCommandLineArgument("TestGame"), qualified));
        Assert.True(GameShortcutManager.MatchesOwnedArguments(
            GameLaunchRequest.CreateCommandLineArgument(qualified), qualified));
        Assert.False(GameShortcutManager.MatchesOwnedArguments(
            GameLaunchRequest.CreateCommandLineArgument("TestGame"), new GameId("ubisoft", "TestGame").ToString()));
    }

    [Fact]
    public void RemovePreservesUnrelatedSameNameFile()
    {
        var manager = CreateManager();
        var game = CreateGame("owned");
        var path = GetDesktopPath(game);
        File.WriteAllText(path, "This file was not created by Crimson.");

        manager.Remove(game);

        Assert.Equal("This file was not created by Crimson.", File.ReadAllText(path));
    }

    [Fact]
    public void RemovePreservesOtherGameWithSameTitle()
    {
        var manager = CreateManager();
        var existingGame = CreateGame("existing");
        var path = GetDesktopPath(existingGame);
        GameShortcutManager.CreateInternetShortcut(path, existingGame.AppName, string.Empty);
        var original = File.ReadAllBytes(path);

        manager.Remove(CreateGame("new"));

        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void CreationDoesNotOverwriteOtherGameWithSameTitle()
    {
        CreateManager();
        var game = CreateGame("existing");
        var path = GetDesktopPath(game);
        GameShortcutManager.CreateInternetShortcut(path, game.AppName, string.Empty);
        var original = File.ReadAllBytes(path);

        Assert.Throws<IOException>(() =>
            GameShortcutManager.CreateInternetShortcut(path, CreateGame("new").AppName, string.Empty));

        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void RemoveDeletesMatchingCrimsonShortcut()
    {
        var manager = CreateManager();
        var game = CreateGame("owned");
        var path = GetDesktopPath(game);
        GameShortcutManager.CreateInternetShortcut(path, game.AppName, string.Empty);

        manager.Remove(game);

        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RemoveDeletesALegacyExecutableShortcut(bool packaged)
    {
        var manager = CreateManager();
        var game = CreateGame("owned");
        var path = Path.ChangeExtension(GetDesktopPath(game), ".lnk");
        LegacyShortcut.Create(path, game.AppName, packaged);

        manager.Remove(game);

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void RemovePreservesAnotherStoresGameWithTheSameNativeIdAndTitle()
    {
        var manager = CreateManager();
        var ea = new LauncherGame { Id = new GameId("ea", "123"), AppTitle = "Same Title" };
        var ubisoft = new LauncherGame { Id = new GameId("ubisoft", "123"), AppTitle = "Same Title" };
        var eaPath = Path.Combine(_root, "desktop", GameShortcutNaming.GetShortcutFileName("Same Title (ea)"));
        var ubisoftPath = Path.Combine(_root, "desktop", GameShortcutNaming.GetShortcutFileName("Same Title (ubisoft)"));
        GameShortcutManager.CreateInternetShortcut(eaPath, ea.AppName, string.Empty);
        GameShortcutManager.CreateInternetShortcut(ubisoftPath, ubisoft.AppName, string.Empty);

        manager.Remove(ea);

        Assert.False(File.Exists(eaPath));
        Assert.True(File.Exists(ubisoftPath));
    }

    [Fact]
    public void RemoveReportsOwnedShortcutDeletionFailureWithoutDeletingTheFile()
    {
        var manager = CreateManager();
        var game = CreateGame("owned");
        var path = GetDesktopPath(game);
        GameShortcutManager.CreateInternetShortcut(path, game.AppName, string.Empty);
        using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var error = Assert.Throws<AggregateException>(() => manager.Remove(game));

        Assert.Contains(error.InnerExceptions, exception => exception is IOException);
        Assert.True(File.Exists(path));
    }

    private GameShortcutManager CreateManager()
    {
        var desktop = Path.Combine(_root, "desktop");
        Directory.CreateDirectory(desktop);
        return new GameShortcutManager(_http, _logger, desktop,
            Path.Combine(_root, "start"), Path.Combine(_root, "icons"));
    }

    private string GetDesktopPath(LauncherGame game) =>
        Path.Combine(_root, "desktop", GameShortcutNaming.GetShortcutFileName(game.AppTitle));

    private static LauncherGame CreateGame(string appName) => new()
    {
        Id = new GameId("epic", appName),
        AppTitle = "Shared Game Title",
    };

    public void Dispose()
    {
        _http.Dispose();
        _logger.Dispose();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}

/// <summary>An executable shortcut as builds before protocol shortcuts wrote it.</summary>
internal static class LegacyShortcut
{
    public static void Create(string path, string argument, bool packaged = true, string? iconPath = null)
    {
        using var link = ShellLinkInterop.Create();
        link.SetPath(packaged ? GameShortcutManager.GetPackagedAliasPath() : Environment.ProcessPath!);
        link.SetArguments(GameLaunchRequest.CreateCommandLineArgument(argument));
        if (iconPath is not null)
            link.SetIconLocation(iconPath, 0);
        link.Save(path);
    }
}
