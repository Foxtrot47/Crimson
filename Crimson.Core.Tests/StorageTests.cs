using Crimson.Core;
using Crimson.Models;
using Crimson.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog;

namespace Crimson.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _appDataPath = Path.Combine(
        Path.GetTempPath(),
        $"crimson-storage-{Guid.NewGuid():N}");
    private readonly ILogger _logger = new LoggerConfiguration().CreateLogger();

    [Fact]
    public async Task UsesInjectedApplicationDataPath()
    {
        var storage = new Storage(_logger, _appDataPath, _appDataPath);

        await storage.SaveSettingsData("test settings");

        Assert.Equal("test settings", storage.GetSettingsData());
        Assert.True(File.Exists(Path.Combine(_appDataPath, "settings.json")));
        Assert.True(Directory.Exists(Path.Combine(_appDataPath, "metadata")));
        Assert.True(Directory.Exists(Path.Combine(_appDataPath, "manifests")));
        Assert.Equal(Path.GetFullPath(_appDataPath), storage.DefaultInstallPath);
    }

    [Fact]
    public void SettingsManagerUsesInjectedPlatformPaths()
    {
        var installPath = Path.Combine(_appDataPath, "games");
        var logsPath = Path.Combine(_appDataPath, "logs");
        var storage = new Storage(_logger, _appDataPath, installPath);
        var settings = new SettingsManager(
            storage,
            NullLogger<SettingsManager>.Instance,
            installPath,
            logsPath);

        Assert.Equal(installPath, settings.DefaultInstallLocation);
        Assert.Equal(logsPath, settings.LogsDirectory);
    }

    [Fact]
    public void RejectsMetadataPathOutsideInjectedRoot()
    {
        var storage = new Storage(_logger, _appDataPath, _appDataPath);
        var fileName = $"escape-{Guid.NewGuid():N}";
        var outsidePath = Path.Combine(Directory.GetParent(_appDataPath)!.FullName, $"{fileName}.json");
        var game = new Game
        {
            AppName = Path.Combine("..", "..", fileName),
            AppTitle = "Escape",
            AssetInfos = null!,
            Metadata = null!
        };

        Assert.Throws<InvalidOperationException>(() => storage.SaveMetaData(game));
        Assert.False(File.Exists(outsidePath));
    }

    [Fact]
    public void FailedInstallStateSaveKeepsThePreviousState()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var storage = new Storage(_logger, _appDataPath, _appDataPath);
        storage.SaveInstallState("previous");
        var path = Path.Combine(_appDataPath, "install_state.json");

        WithReadOnly(path, () => Assert.Throws<UnauthorizedAccessException>(() => storage.SaveInstallState("next")));

        Assert.Equal("previous", storage.GetInstallState());
        Assert.Empty(Directory.EnumerateFiles(_appDataPath, "*.tmp"));
    }

    [Fact]
    public void FailedLocalStateSaveKeepsThePreviousStateOnDisk()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var storage = new Storage(_logger, _appDataPath, _appDataPath);
        storage.AddToLocalAppState("kept", new LocalAppState { AppName = "kept", InstallStatus = InstallState.Installed });
        var path = Path.Combine(_appDataPath, "localstate.json");

        WithReadOnly(path, () => Assert.Throws<UnauthorizedAccessException>(() =>
            storage.AddToLocalAppState("added", new LocalAppState { AppName = "added" })));

        var reloaded = new Storage(_logger, _appDataPath, _appDataPath).LocalAppStateDictionary;
        Assert.Equal(InstallState.Installed, Assert.Single(reloaded).Value.InstallStatus);
        Assert.Empty(Directory.EnumerateFiles(_appDataPath, "*.tmp"));
    }

    private static void WithReadOnly(string path, Action action)
    {
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try { action(); }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    public void Dispose()
    {
        if (Directory.Exists(_appDataPath))
            Directory.Delete(_appDataPath, recursive: true);
    }
}
