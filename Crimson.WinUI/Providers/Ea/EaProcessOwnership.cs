using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Crimson.Providers.Ea;

/// <summary>
/// Decides which processes belong to an EA installation: the same Windows session as this helper and an image inside the
/// install folder. EA AntiCheat strips memory-read access from the game it protects, so the image path is read with limited
/// query access, never through <see cref="Process.MainModule"/>.
/// </summary>
internal sealed partial class EaProcessOwnership
{
    private const uint QueryLimitedInformation = 0x1000;
    private const int ImagePathCapacity = 32768;
    private const uint InetFamily = 2;
    private const int TcpTableOwnerPidConnections = 4;
    private const uint InsufficientBuffer = 122;
    private const int TcpRowBytes = 24;
    private static readonly uint s_currentSession = (uint)Process.GetCurrentProcess().SessionId;
    private readonly string _installRoot;
    private readonly char[] _buffer = new char[ImagePathCapacity];
    private readonly object _sync = new();

    public EaProcessOwnership(string installRoot) =>
        _installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installRoot));

    /// <summary>Whether the process at the client end of an accepted loopback connection belongs to the installation.</summary>
    public bool IsOwnedConnection(IPEndPoint server, IPEndPoint client) =>
        ConnectionOwner(server, client) is { } pid && IsOwned(pid);

    /// <summary>Whether the process runs in this session from an image inside the installation.</summary>
    public bool IsOwned(int pid) => pid != Environment.ProcessId && IsSameSession(pid) && IsUnderRoot(ImagePath(pid));

    /// <summary>
    /// Like <see cref="IsOwned"/>, but a process of this session whose image cannot be read counts as owned. Only for
    /// keeping supervision alive, never for granting access.
    /// </summary>
    public bool MayBeOwned(int pid) =>
        pid != Environment.ProcessId && IsSameSession(pid) && (ImagePath(pid) is not { } image || IsUnderRoot(image));

    /// <summary>Whether any process of the installation still runs, such as an activation tool that has yet to start the game.</summary>
    public bool IsAnyRunning()
    {
        var running = false;
        foreach (var process in Process.GetProcesses())
            using (process) running = running || IsOwned(process.Id);
        return running;
    }

    /// <summary>Ends every process of the installation, such as the anti-cheat launcher and the game it started.</summary>
    public void TerminateAll()
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (!IsOwned(process.Id)) continue;
                try { process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or
                    System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { }
            }
        }
    }

    private bool IsUnderRoot(string? image)
    {
        if (image is null) return false;
        try
        {
            return Path.GetFullPath(image).StartsWith(_installRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private static bool IsSameSession(int pid) => ProcessIdToSessionId((uint)pid, out var session) && session == s_currentSession;

    private unsafe string? ImagePath(int pid)
    {
        using var handle = OpenProcess(QueryLimitedInformation, false, (uint)pid);
        if (handle.IsInvalid) return null;
        lock (_sync)
        {
            fixed (char* name = _buffer)
            {
                var length = _buffer.Length;
                return QueryFullProcessImageName(handle, 0, name, ref length) ? new string(_buffer, 0, length) : null;
            }
        }
    }

    /// <summary>
    /// Maps an accepted IPv4 connection to the process that opened it: its row in the TCP table has the client endpoint as the
    /// local address and the server endpoint as the remote address.
    /// </summary>
    private static int? ConnectionOwner(IPEndPoint server, IPEndPoint client)
    {
        if (server.AddressFamily != AddressFamily.InterNetwork || client.AddressFamily != AddressFamily.InterNetwork) return null;
        uint size = 0;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var table = size == 0 ? IntPtr.Zero : Marshal.AllocHGlobal((int)size);
            try
            {
                var result = GetExtendedTcpTable(table, ref size, false, InetFamily, TcpTableOwnerPidConnections, 0);
                if (result == InsufficientBuffer) continue;
                return result == 0 && table != IntPtr.Zero ? FindOwner(table, server, client) : null;
            }
            finally { if (table != IntPtr.Zero) Marshal.FreeHGlobal(table); }
        }
        return null;
    }

    private static int? FindOwner(IntPtr table, IPEndPoint server, IPEndPoint client)
    {
        var count = Marshal.ReadInt32(table);
        for (var index = 0; index < count; index++)
        {
            var row = table + 4 + index * TcpRowBytes;
            if (IsEndpoint(row, 4, client) && IsEndpoint(row, 12, server)) return Marshal.ReadInt32(row, 20);
        }
        return null;
    }
    private static bool IsEndpoint(IntPtr row, int offset, IPEndPoint endpoint) =>
        Address(row, offset).Equals(endpoint.Address) && Port(row, offset + 4) == endpoint.Port;

    // MIB_TCPROW_OWNER_PID stores addresses and ports in network byte order.
    private static IPAddress Address(IntPtr row, int offset) => new((uint)Marshal.ReadInt32(row, offset));
    private static int Port(IntPtr row, int offset)
    {
        var value = (uint)Marshal.ReadInt32(row, offset);
        return (int)(((value & 0xFF) << 8) | ((value >> 8) & 0xFF));
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(IntPtr table, ref uint size, [MarshalAs(UnmanagedType.Bool)] bool order,
        uint family, int tableClass, uint reserved);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char* name, ref int size);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ProcessIdToSessionId(uint processId, out uint sessionId);
}
