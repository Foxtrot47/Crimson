using System.Runtime.InteropServices;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Utils;
using Serilog;

namespace Crimson.Tests;

public sealed class GameShortcutManagerTests
{
    [Theory]
    [InlineData("Game/Name", "Game_Name.url")]
    [InlineData("...", "Game.url")]
    public void ShortcutFileNameIsSafe(string title, string expected)
    {
        Assert.Equal(expected, GameShortcutNaming.GetShortcutFileName(title));
    }

    [Fact]
    public void IconFileNameDoesNotContainPathSeparators()
    {
        Assert.Equal("Game_Name.ico", GameShortcutNaming.GetIconFileName("Game/Name"));
    }

    [Fact]
    public async Task GameArtworkCanBeWrittenAsIcon()
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        var path = Path.Combine(Path.GetTempPath(), $"crimson-{Guid.NewGuid():N}.ico");
        await using var source = new NonSeekableReadStream(Convert.FromBase64String(png));

        try
        {
            await GameShortcutManager.CreateIconFileAsync(source, path);
            var header = await File.ReadAllBytesAsync(path);
            Assert.Equal([0, 0, 1, 0, 1, 0], header[..6]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void GameShortcutLaunchesThroughTheProtocolWithoutNamingCrimsonExe()
    {
        var path = Path.Combine(Path.GetTempPath(), $"crimson-{Guid.NewGuid():N}.url");
        // A non-ASCII profile folder must survive the round trip.
        const string iconPath = "C:\\Users\\Jösé\\Icons\\TestGame.ico";

        try
        {
            GameShortcutManager.CreateInternetShortcut(path, "epic:TestGame", iconPath);

            var text = File.ReadAllText(path);
            Assert.Contains("URL=crimson://launch", text);
            Assert.DoesNotContain(".exe", text, StringComparison.OrdinalIgnoreCase);
            var shell = Type.GetTypeFromProgID("WScript.Shell")!;
            dynamic host = Activator.CreateInstance(shell)!;
            try
            {
                dynamic shortcut = host.CreateShortcut(path);
                Assert.True(GameLaunchRequest.TryParse(new Uri((string)shortcut.TargetPath), out var appName));
                Assert.Equal("epic:TestGame", appName);
                Marshal.FinalReleaseComObject(shortcut);
            }
            finally
            {
                Marshal.FinalReleaseComObject(host);
            }
            Assert.Equal(iconPath, IconOf(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LegacyExecutableShortcutsAreRewrittenAsProtocolShortcuts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"crimson-shortcuts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var legacy = Path.Combine(root, "Test Game (ubisoft).lnk");
        var unqualifiedEpic = Path.Combine(root, "Old Epic.lnk");
        var unrelated = Path.Combine(root, "Other.lnk");
        LegacyShortcut.Create(legacy, "ubisoft:5408", packaged: false, iconPath: "C:\\Icons\\game.ico");
        LegacyShortcut.Create(unqualifiedEpic, "TestGame");
        using (var other = ShellLinkInterop.Create())
        {
            other.SetPath(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
            other.SetArguments(GameLaunchRequest.CreateCommandLineArgument("ubisoft:5408"));
            other.Save(unrelated);
        }
        using var client = new HttpClient();
        using var logger = new LoggerConfiguration().CreateLogger();
        var manager = new GameShortcutManager(client, logger, root, root, Path.Combine(root, "icons"));

        try
        {
            manager.UpgradeLegacyShortcuts(root);

            Assert.False(File.Exists(legacy));
            Assert.False(File.Exists(unqualifiedEpic));
            Assert.True(File.Exists(unrelated));
            Assert.Equal("C:\\Icons\\game.ico", IconOf(Path.ChangeExtension(legacy, ".url")));
            // The rewritten shortcuts belong to their games: uninstalling removes them.
            manager.Remove(new LauncherGame { Id = new GameId("ubisoft", "5408"), AppTitle = "Test Game" });
            manager.Remove(new LauncherGame { Id = new GameId("epic", "TestGame"), AppTitle = "Old Epic" });
            Assert.Equal([unrelated], Directory.EnumerateFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>The icon Explorer reads: the Unicode section (UTF-7 encoded) when present, else the ANSI one.</summary>
    private static string? IconOf(string urlPath)
    {
        var lines = File.ReadAllLines(urlPath);
        string? Read(string section)
        {
            var inSection = false;
            foreach (var line in lines)
            {
                if (line.StartsWith('['))
                    inSection = line == $"[{section}]";
                else if (inSection && line.StartsWith("IconFile=", StringComparison.Ordinal))
                    return line["IconFile=".Length..];
            }
            return null;
        }
#pragma warning disable SYSLIB0001 // The shell stores Unicode .url values as UTF-7.
        return Read("InternetShortcut.W") is { } unicode
            ? System.Text.Encoding.UTF7.GetString(System.Text.Encoding.ASCII.GetBytes(unicode))
            : Read("InternetShortcut");
#pragma warning restore SYSLIB0001
    }

    [Fact]
    public void ShortcutArtifactsCanBeRemoved()
    {
        var root = Path.Combine(Path.GetTempPath(), $"crimson-shortcuts-{Guid.NewGuid():N}");
        var desktopDirectory = Path.Combine(root, "desktop");
        var startMenuDirectory = Path.Combine(root, "start");
        var iconDirectory = Path.Combine(root, "icons");
        var game = new LauncherGame
        {
            Id = new GameId("epic", "TestGame"),
            AppTitle = "Test Game",
        };
        var shortcutName = GameShortcutNaming.GetShortcutFileName(game.AppTitle);
        var desktopShortcut = Path.Combine(desktopDirectory, shortcutName);
        var startMenuShortcut = Path.Combine(startMenuDirectory, shortcutName);
        var iconPath = Path.Combine(
            iconDirectory,
            "games",
            GameShortcutNaming.GetIconFileName(game.Id.LocalId));
        var unrelatedShortcut = Path.Combine(startMenuDirectory, "Other Game.lnk");

        Directory.CreateDirectory(desktopDirectory);
        Directory.CreateDirectory(startMenuDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(iconPath)!);
        GameShortcutManager.CreateInternetShortcut(desktopShortcut, game.AppName, iconPath);
        GameShortcutManager.CreateInternetShortcut(startMenuShortcut, game.AppName, iconPath);
        File.WriteAllText(iconPath, string.Empty);
        File.WriteAllText(unrelatedShortcut, string.Empty);

        using var client = new HttpClient();
        using var logger = new LoggerConfiguration().CreateLogger();
        var manager = new GameShortcutManager(
            client,
            logger,
            desktopDirectory,
            startMenuDirectory,
            iconDirectory);

        try
        {
            manager.Remove(game);

            Assert.False(File.Exists(desktopShortcut));
            Assert.False(File.Exists(startMenuShortcut));
            Assert.False(File.Exists(iconPath));
            Assert.True(File.Exists(unrelatedShortcut));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
