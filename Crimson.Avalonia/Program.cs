using System;
using AtomUI;
using AtomUI.Desktop.Controls;
using Avalonia;
using TKCode.Arc;
using TKCode.Arc.Fonts;

namespace Crimson.Avalonia;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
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
