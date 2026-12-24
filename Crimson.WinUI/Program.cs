using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Crimson;

public static class Program
{
    private static IntPtr _redirectEventHandle;

    [STAThread]
    private static int Main(string[] args)
    {
        if (RunHelper(args) is { } exitCode) return exitCode;

        // A helper may still be replacing files: the old instance is gone, so wait rather than start on half an install.
        Updates.UpdateApplyLock.WaitForFinish(Updates.WindowsPortableUpdateInstaller.InstallDirectory, TimeSpan.FromSeconds(60));

        WinRT.ComWrappersSupport.InitializeComWrappers();
        var activationArguments = AppInstance.GetCurrent().GetActivatedEventArgs();
        var mainInstance = AppInstance.FindOrRegisterForKey("Crimson");

        if (!mainInstance.IsCurrent)
        {
            RedirectActivation(activationArguments, mainInstance);
            return 0;
        }

        // A verified update left over from an earlier session is installed before any window appears. A launch that
        // carries a request (a game shortcut) is served first; the update waits for the next plain start. A running EA
        // session host executes a copy of this build and loads its files, so the update also waits until that game ends.
        if (args.Length == 0 && activationArguments.Kind == ExtendedActivationKind.Launch &&
            !Providers.Ea.EaRuntime.IsHostRunning() &&
            Updates.WindowsPortableUpdateInstaller.TryApplyPending()) return 0;

        App.InitialActivationArguments = activationArguments;
        mainInstance.Activated += (_, redirectedArguments) =>
            App.RouteActivation(redirectedArguments);

        Application.Start(_ =>
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(dispatcher));
            new App();
        });
        return 0;
    }

    /// <summary>
    /// Runs this executable as a helper process, with no window and no single-instance redirection. Null for a normal start.
    /// </summary>
    private static int? RunHelper(string[] args)
    {
        if (args.Length == 1 && args[0] == Providers.Ea.EaRuntime.HostArgument)
            return Providers.Ea.EaSessionHost.Run();

        // The elevated Ubisoft setup helper exchanges one request over a private pipe, with no mutable request file on disk.
        if (args.Length == 4 && args[0] == Providers.Ubisoft.UbisoftSystemSetupPolicy.HelperArgument)
            return Providers.Ubisoft.UbisoftElevatedSystemSetup.Run(args[1], args[2], args[3]);

        // The update helper replaces the install folder after this process's parent exits, so it must not depend on the
        // files it is about to replace.
        if (args.Length == 5 && args[0] == Updates.PortableUpdateHelper.Argument)
            return Updates.PortableUpdateHelper.Run(args[1], args[2], args[3], args[4]);

        return null;
    }

    private static void RedirectActivation(
        AppActivationArguments activationArguments,
        AppInstance mainInstance)
    {
        _redirectEventHandle = CreateEvent(IntPtr.Zero, true, false, null);
        Task.Run(async () =>
        {
            try
            {
                await mainInstance.RedirectActivationToAsync(activationArguments);
            }
            finally
            {
                SetEvent(_redirectEventHandle);
            }
        });

        _ = CoWaitForMultipleObjects(0, uint.MaxValue, 1, [_redirectEventHandle], out _);
        CloseHandle(_redirectEventHandle);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateEvent(
        IntPtr eventAttributes,
        bool manualReset,
        bool initialState,
        string? name);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(IntPtr handle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("ole32.dll")]
    private static extern uint CoWaitForMultipleObjects(
        uint flags,
        uint milliseconds,
        ulong handleCount,
        IntPtr[] handles,
        out uint index);
}
