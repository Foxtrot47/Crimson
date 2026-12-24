using System;
using System.Diagnostics;
using AtomUI;
using AtomUI.Desktop.Controls;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using Crimson.Providers.Ubisoft;
using TKCode.Arc;
using TKCode.Arc.Fonts;

namespace Crimson.Avalonia;

internal static class Program
{
    /// <summary>Set before shutting down to have a fresh process take over.</summary>
    internal static bool RestartOnExit { get; set; }

    [STAThread]
    public static int Main(string[] args)
    {
        // The elevated Ubisoft setup helper exchanges one request over a private pipe and exits: no window
        // and no single-instance forwarding.
        if (args.Length == 4 && args[0] == UbisoftSystemSetupPolicy.HelperArgument)
            return UbisoftElevatedSystemSetup.Run(args[1], args[2], args[3]);

        int exitCode;
        using (var singleInstance = new Services.SingleInstanceService())
        {
            if (!singleInstance.IsPrimary)
            {
                Services.SingleInstanceService.TrySend(args);
                return 0;
            }

            Services.CrimsonServices.Initialize();
            singleInstance.ActivationReceived += Services.ActivationRouter.Handle;
            singleInstance.StartListening();

            exitCode = AppBuilder.Configure<App>()
                .UsePlatformDetect()
                .With(new FontManagerOptions { DefaultFamilyName = Services.ThemeService.FontFamily })
                .ConfigureFonts(fonts => fonts.AddFontCollection(new EmbeddedFontCollection(
                    new Uri(Services.ThemeService.FontCollection),
                    new Uri("avares://Crimson.Avalonia/Assets/Fonts"))))
                .WithArcFonts()
                .UseAtomUI(builder =>
                {
                    builder.UseDesktopControls();
                    builder.UseArc();
                })
                .LogToTrace()
                .StartWithClassicDesktopLifetime(args);
        }

        // Only now: a new process hands over to any instance that still holds the claim, and exits.
        if (RestartOnExit)
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true });
        return exitCode;
    }
}
