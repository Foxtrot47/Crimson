using System;
using AtomUI;
using AtomUI.Desktop.Controls;
using Avalonia;
using Crimson.Providers.Ubisoft;
using TKCode.Arc;
using TKCode.Arc.Fonts;

namespace Crimson.Avalonia;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // The elevated Ubisoft setup helper exchanges one request over a private pipe and exits: no window
        // and no single-instance forwarding.
        if (args.Length == 4 && args[0] == UbisoftSystemSetupPolicy.HelperArgument)
            return UbisoftElevatedSystemSetup.Run(args[1], args[2], args[3]);

        using var singleInstance = new Services.SingleInstanceService();
        if (!singleInstance.IsPrimary)
        {
            Services.SingleInstanceService.TrySend(args);
            return 0;
        }

        Services.CrimsonServices.Initialize();
        singleInstance.ActivationReceived += Services.ActivationRouter.Handle;
        singleInstance.StartListening();

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .WithArcFonts()
            .UseAtomUI(builder =>
            {
                builder.UseDesktopControls();
                builder.UseArc();
            })
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args);
    }
}
