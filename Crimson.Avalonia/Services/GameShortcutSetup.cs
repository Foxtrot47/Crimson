using System;
using System.IO;
using System.Runtime.InteropServices;
using Crimson.Core;
using Microsoft.Win32;
using Serilog;

namespace Crimson.Avalonia.Services;

/// <summary>Game shortcuts open <c>crimson:</c> URIs, which only work while some build handles the protocol.</summary>
internal static class GameShortcutSetup
{
    private const int AssocStrExecutable = 2;

    public static void Prepare()
    {
        var log = CrimsonServices.Get<ILogger>();
        try
        {
            // Another Crimson build that already handles the protocol keeps it.
            if (!HasProtocolHandler(GameLaunchRequest.ProtocolScheme) && Environment.ProcessPath is { } executable)
                RegisterProtocol(GameLaunchRequest.ProtocolScheme, executable);
        }
        catch (Exception exception)
        {
            log.Warning(exception, "Failed to register the {Scheme} protocol", GameLaunchRequest.ProtocolScheme);
        }

        CrimsonServices.Get<GameShortcutManager>().UpgradeLegacyShortcuts();
    }

    /// <summary>A handler whose executable is gone (a moved or deleted portable build) does not count.</summary>
    internal static bool HasProtocolHandler(string scheme)
    {
        var buffer = new char[1024];
        var length = (uint)buffer.Length;
        return AssocQueryStringW(0, AssocStrExecutable, scheme, "open", buffer, ref length) == 0 &&
            File.Exists(new string(buffer, 0, Math.Max(0, (int)length - 1)));
    }

    internal static void RegisterProtocol(string scheme, string executable)
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{scheme}");
        key.SetValue(null, $"URL:{scheme}");
        key.SetValue("URL Protocol", string.Empty);
        using var icon = key.CreateSubKey("DefaultIcon");
        icon.SetValue(null, $"{executable},0");
        using var command = key.CreateSubKey(@"shell\open\command");
        command.SetValue(null, $"\"{executable}\" \"%1\"");
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(
        uint flags, int kind, string association, string? extra, [Out] char[] result, ref uint length);
}
