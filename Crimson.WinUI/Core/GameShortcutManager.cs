using Crimson.Providers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Models;
using Serilog;
using Windows.ApplicationModel;
using Windows.Graphics.Imaging;

namespace Crimson.Core;

public sealed class GameShortcutManager : IGameShortcutManager
{
    private readonly HttpClient _httpClient;
    private readonly ILogger _log;
    private readonly string _desktopDirectory;
    private readonly string _startMenuDirectory;
    private readonly string _iconDirectory;
    private readonly IReadOnlyDictionary<string, IProviderContentPolicy> _policies;

    public GameShortcutManager(HttpClient httpClient, ILogger log, IEnumerable<IProviderContentPolicy>? policies = null)
        : this(
            httpClient,
            log,
            policies,
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                "Programs",
                "Crimson Games"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Crimson",
                "shortcut-icons"))
    {
    }

    internal GameShortcutManager(
        HttpClient httpClient,
        ILogger log,
        IEnumerable<IProviderContentPolicy>? policies,
        string desktopDirectory,
        string startMenuDirectory,
        string iconDirectory)
    {
        _httpClient = httpClient;
        _log = log;
        _desktopDirectory = desktopDirectory;
        _startMenuDirectory = startMenuDirectory;
        _iconDirectory = iconDirectory;
        _policies = (policies ?? []).ToDictionary(policy => policy.ProviderId, StringComparer.Ordinal);
    }

    internal GameShortcutManager(
        HttpClient httpClient,
        ILogger log,
        string desktopDirectory,
        string startMenuDirectory,
        string iconDirectory)
        : this(httpClient, log, null, desktopDirectory, startMenuDirectory, iconDirectory)
    {
    }

    public async Task CreateAsync(LauncherGame game, GameShortcutLocation location, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetShortcutPath(game, location);
        RequireAvailableShortcutPath(path, game.AppName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var iconPath = await GetIconPathAsync(game, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        CreateInternetShortcut(path, game.AppName, iconPath);
        // The new shortcut replaces this game's executable shortcut from older builds.
        RemoveOwnedShortcut(GetLegacyShortcutPath(path), game.AppName);
    }

    public void Remove(LauncherGame game)
    {
        var startMenu = GetShortcutPath(game, GameShortcutLocation.StartMenu);
        var desktop = GetShortcutPath(game, GameShortcutLocation.Desktop);
        var errors = new[]
        {
            RemoveOwnedShortcut(startMenu, game.AppName),
            RemoveOwnedShortcut(GetLegacyShortcutPath(startMenu), game.AppName),
            RemoveOwnedShortcut(desktop, game.AppName),
            RemoveOwnedShortcut(GetLegacyShortcutPath(desktop), game.AppName),
            TryDeleteFile(Path.Combine(_iconDirectory, "games", GetIconFileName(game.Id)), game.AppName)
        }.OfType<Exception>().ToArray();
        if (errors.Length > 0) throw new AggregateException("Shortcut cleanup failed.", errors);
    }

    /// <summary>
    /// Rewrites executable shortcuts written by older builds as protocol shortcuts. Windows resolves a running
    /// executable to any Start menu shortcut that targets it, so a game shortcut pointing at Crimson.exe gave the
    /// launcher that game's icon in the taskbar and Task Manager.
    /// </summary>
    public void UpgradeLegacyShortcuts()
    {
        UpgradeLegacyShortcuts(_startMenuDirectory);
        UpgradeLegacyShortcuts(_desktopDirectory);
    }

    internal void UpgradeLegacyShortcuts(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var legacyPath in Directory.EnumerateFiles(directory, "*.lnk"))
        {
            try
            {
                string appName;
                string iconPath;
                using (var link = ShellLinkInterop.Create())
                {
                    link.Load(legacyPath);
                    if (!TargetsCrimson(link.GetPath()) ||
                        !GameLaunchRequest.TryParseCommandLine(link.GetArguments(), out var argument))
                        continue;
                    // Older Epic shortcuts carry the unqualified app name.
                    appName = GameId.Parse(argument).ToString();
                    iconPath = link.GetIconLocation().Path;
                }

                var path = Path.ChangeExtension(legacyPath, ".url");
                if (File.Exists(path) && !IsOwnedShortcut(path, appName)) continue;
                CreateInternetShortcut(path, appName, iconPath);
                File.Delete(legacyPath);
            }
            catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                _log.Warning(ex, "Failed to upgrade the legacy game shortcut {Path}", legacyPath);
            }
        }
    }

    private string GetShortcutPath(LauncherGame game, GameShortcutLocation location)
    {
        var directory = location == GameShortcutLocation.Desktop
            ? _desktopDirectory
            : _startMenuDirectory;
        return Path.Combine(directory, GameShortcutNaming.GetShortcutFileName(game.Id.ProviderId == GameId.LegacyProviderId ? game.AppTitle : $"{game.AppTitle} ({game.Id.ProviderId})"));
    }

    private static string GetLegacyShortcutPath(string path) => Path.ChangeExtension(path, ".lnk");

    private Exception? RemoveOwnedShortcut(string path, string appName) =>
        IsOwnedShortcut(path, appName) ? TryDeleteFile(path, appName) : null;

    private static void RequireAvailableShortcutPath(string path, string appName)
    {
        if (File.Exists(path) && !IsOwnedShortcut(path, appName))
            throw new IOException("An unrelated file already occupies the requested shortcut path.");
    }

    private static bool IsOwnedShortcut(string path, string appName)
    {
        if (!File.Exists(path))
            return false;

        try
        {
            return ReadShortcutOwnership(path, appName);
        }
        catch (COMException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool ReadShortcutOwnership(string path, string appName)
    {
        if (string.Equals(Path.GetExtension(path), ".url", StringComparison.OrdinalIgnoreCase))
        {
            return OnSingleThreadedApartment(() =>
            {
                using var shortcut = ShellLinkInterop.CreateInternetShortcut();
                shortcut.Load(path);
                return Uri.TryCreate(shortcut.GetUrl(), UriKind.Absolute, out var uri) &&
                    GameLaunchRequest.TryParse(uri, out var launched) &&
                    string.Equals(launched, appName, StringComparison.Ordinal);
            });
        }

        using var link = ShellLinkInterop.Create();
        link.Load(path);
        return TargetsCrimson(link.GetPath()) && MatchesOwnedArguments(link.GetArguments(), appName);
    }

    private static bool TargetsCrimson(string target) =>
        string.Equals(target, GetPackagedAliasPath(), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(target, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Accepts the current qualified command line and the unqualified Epic form written by older builds.</summary>
    internal static bool MatchesOwnedArguments(string actual, string appName)
    {
        if (string.Equals(actual, GameLaunchRequest.CreateCommandLineArgument(appName), StringComparison.Ordinal))
            return true;
        var id = GameId.Parse(appName);
        return id.ProviderId == GameId.LegacyProviderId &&
            string.Equals(actual, GameLaunchRequest.CreateCommandLineArgument(id.LocalId), StringComparison.Ordinal);
    }

    // Epic keeps its historical icon names so existing shortcuts are not orphaned.
    private static string GetIconFileName(GameId id) => id.ProviderId == GameId.LegacyProviderId
        ? GameShortcutNaming.GetIconFileName(id.LocalId) : ProviderDataPaths.GameFileKey(id) + ".ico";

    private Exception? TryDeleteFile(string path, string appName)
    {
        try
        {
            File.Delete(path);
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to remove shortcut artifact {Path} for {AppName}", path, appName);
            return ex;
        }
    }

    private async Task<string> GetIconPathAsync(LauncherGame game, CancellationToken cancellationToken)
    {
        var gameIconDirectory = Path.Combine(_iconDirectory, "games");
        Directory.CreateDirectory(gameIconDirectory);
        var iconPath = Path.Combine(gameIconDirectory, GetIconFileName(game.Id));
        if (File.Exists(iconPath))
            return iconPath;

        var imageUrl = FindImageUrl(game);
        if (!string.IsNullOrWhiteSpace(imageUrl) && _policies.TryGetValue(game.Id.ProviderId, out var policy))
        {
            try
            {
                var imageUri = policy.RequireArtworkUri(imageUrl);
                await using var source = await _httpClient.GetStreamAsync(imageUri, cancellationToken);
                await CreateIconFileAsync(source, iconPath);
                return iconPath;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Failed to create shortcut icon for {AppName}", game.AppName);
            }
        }

        return await GetCrimsonIconPathAsync();
    }

    private async Task<string> GetCrimsonIconPathAsync()
    {
        var iconPath = Path.Combine(_iconDirectory, "Crimson.ico");
        if (File.Exists(iconPath))
            return iconPath;

        try
        {
            var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Square150x150Logo.scale-200.png");
            await using var source = File.OpenRead(logoPath);
            await CreateIconFileAsync(source, iconPath);
            return iconPath;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to create the Crimson shortcut icon");
            return Environment.ProcessPath ?? string.Empty;
        }
    }

    private static string? FindImageUrl(LauncherGame game) => game.CoverImageUrl ?? game.LandscapeImageUrl;

    internal static async Task CreateIconFileAsync(Stream source, string path)
    {
        var (png, size) = await CreateSquarePngAsync(source);
        WriteIcon(path, png, size);
    }

    private static async Task<(byte[] Png, uint Size)> CreateSquarePngAsync(Stream source)
    {
        using var bufferedSource = new MemoryStream();
        await source.CopyToAsync(bufferedSource);
        bufferedSource.Position = 0;
        using var sourceStream = bufferedSource.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(sourceStream);
        var edge = Math.Min(decoder.PixelWidth, decoder.PixelHeight);
        var size = Math.Min(edge, 256u);
        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        var croppedPixels = CropSquare(
            pixels.DetachPixelData(),
            decoder.PixelWidth,
            decoder.PixelHeight,
            edge);

        using var png = new MemoryStream();
        using var output = png.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            edge,
            edge,
            decoder.DpiX > 0 ? decoder.DpiX : 96,
            decoder.DpiY > 0 ? decoder.DpiY : 96,
            croppedPixels);
        encoder.BitmapTransform.ScaledWidth = size;
        encoder.BitmapTransform.ScaledHeight = size;
        encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
        await encoder.FlushAsync();
        return (png.ToArray(), size);
    }

    private static byte[] CropSquare(byte[] source, uint width, uint height, uint edge)
    {
        var edgeLength = checked((int)edge);
        var rowBytes = checked(edgeLength * 4);
        var result = new byte[checked(rowBytes * edgeLength)];
        var x = (width - edge) / 2;
        var y = (height - edge) / 2;
        for (var row = 0; row < edgeLength; row++)
        {
            var sourceOffset = checked((int)(((y + (uint)row) * width + x) * 4));
            Buffer.BlockCopy(source, sourceOffset, result, row * rowBytes, rowBytes);
        }

        return result;
    }

    private static void WriteIcon(string path, byte[] png, uint size)
    {
        using var output = File.Create(path);
        using var writer = new BinaryWriter(output);
        writer.Write((ushort)0);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(size >= 256 ? (byte)0 : (byte)size);
        writer.Write(size >= 256 ? (byte)0 : (byte)size);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write((ushort)1);
        writer.Write((ushort)32);
        writer.Write((uint)png.Length);
        writer.Write((uint)22);
        writer.Write(png);
    }

    /// <summary>
    /// A <c>crimson:</c> protocol shortcut. It names no executable, so Windows never mistakes it for the
    /// launcher's own Start menu entry.
    /// </summary>
    internal static void CreateInternetShortcut(string path, string appName, string iconPath)
    {
        RequireAvailableShortcutPath(path, appName);
        OnSingleThreadedApartment(() =>
        {
            using var shortcut = ShellLinkInterop.CreateInternetShortcut();
            shortcut.SetUrl(GameLaunchRequest.CreateProtocolUri(appName).AbsoluteUri);
            if (!string.IsNullOrEmpty(iconPath))
                shortcut.SetIconLocation(iconPath, 0);
            shortcut.Save(path);
            return true;
        });
    }

    /// <summary>
    /// The Internet shortcut object is apartment-threaded and its interfaces have no registered proxies, so it
    /// must be created and used on a single-threaded apartment; callers here run on the thread pool.
    /// </summary>
    private static T OnSingleThreadedApartment<T>(Func<T> action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return action();

        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return result;
    }

    internal static string GetPackagedAliasPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft",
        "WindowsApps",
        "crimson.exe");

    internal static bool IsPackaged()
    {
        try
        {
            _ = Package.Current.Id.Name;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
