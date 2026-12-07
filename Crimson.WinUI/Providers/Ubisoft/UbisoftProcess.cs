using System;
using System.Collections;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Crimson.Providers.Ubisoft;

/// <summary>
/// Starts the game the way <c>UbisoftGameLauncher.exe</c> does. Every Ubisoft runtime (<c>uplay_r1</c>, <c>uplay_aux_r1</c>,
/// <c>uplay_r2</c>) restarts the game through that starter unless <c>UPLAY_ARGUMENTS</c> is set; with it set, the game
/// registers on the runtime pipes directly. No handles are inherited.
/// </summary>
internal sealed class UbisoftProcess : IDisposable
{
    /// <summary>The starter's own variables. Crimson serves no overlay, so the overlay UI is turned off.</summary>
    private static readonly (string Name, string Value)[] StarterEnvironment =
        [("UPLAY_ARGUMENTS", "-uplay_overlay_no_ui"), ("UPC_GAME_STARTER_RUNNING", "TRUE")];

    private SafeProcessHandle? _process;

    internal void Start(string executable, string arguments, string workingDirectory)
    {
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        // The launch plan comes from the product configuration, confined to the installation. No shell is involved.
        var command = new StringBuilder("\"" + executable + "\"" + (string.IsNullOrWhiteSpace(arguments) ? "" : " " + arguments));
        if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false, CreateUnicodeEnvironment,
            EnvironmentBlock(), workingDirectory, ref startup, out var info)) throw new Win32Exception();
        CloseHandle(info.Thread);
        _process = new SafeProcessHandle(info.Process, true);
    }

    /// <summary>Crimson's environment with the starter variables replacing any inherited values, sorted as Windows expects.</summary>
    private static string EnvironmentBlock()
    {
        var variables = Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in StarterEnvironment) variables[name] = value;
        var block = new StringBuilder();
        foreach (var (name, value) in variables.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            block.Append(name).Append('=').Append(value).Append('\0');
        return block.Append('\0').ToString();
    }

    /// <summary>Ends the game when the launcher cannot serve it, so its own error box does not linger.</summary>
    internal void Terminate()
    {
        if (_process is null || _process.IsInvalid) return;
        try { TerminateProcess(_process, 1); }
        catch (InvalidOperationException) { } // the handle was disposed by a concurrent teardown
    }
    internal async Task WaitForExit(CancellationToken token)
    {
        if (_process is null) throw new InvalidOperationException("Game process has not started.");
        while (true)
        {
            var result = WaitForSingleObject(_process, 0);
            if (result == 0) return;
            if (result != 258) throw new Win32Exception();
            await Task.Delay(250, token);
        }
    }
    public void Dispose() => _process?.Dispose();

    private const uint CreateUnicodeEnvironment = 0x400;
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, StdInput, StdOutput, StdError;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }
    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcess(string application, StringBuilder command,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags, string environment, string directory, ref StartupInfo startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
