using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Serilog;

namespace Crimson.WinUI.Core;

/// <summary>
/// Starts game processes inside a Windows job object so process-tree exit is observed, not
/// just the launcher executable. Games like Control ship a bootstrapper (Control.exe) that
/// spawns the real renderer (Control_DX12.exe) and exits immediately; waiting on the
/// spawned process alone would report the session as over seconds after launch and upload
/// stale saves. The job reports once the last process in the tree — including children
/// spawned later — has exited.
/// Games also start programs that outlive them, such as Logitech's wheel software or a store
/// client. Those run from outside the game's folder and only count while the game may still
/// be on its way through them.
/// The process is created suspended and assigned to the job before it is resumed, so no
/// child can escape tracking. If job assignment is not allowed (the process is already in
/// a restrictive job) the launcher falls back to tracking the root process only.
/// Uses the supplied executable, arguments, working directory and process-local environment.
/// </summary>
public sealed class WindowsGameProcessLauncher : IGameProcessLauncher
{
    private static readonly TimeSpan s_handOffLimit = TimeSpan.FromMinutes(2);
    private readonly ILogger? _log;
    private readonly TimeSpan _handOffLimit;

    /// <param name="handOffLimit">How long a program outside the game's folder may take to start the real game.</param>
    public WindowsGameProcessLauncher(ILogger? log = null, TimeSpan? handOffLimit = null)
    {
        _log = log;
        _handOffLimit = handOffLimit ?? s_handOffLimit;
    }

    public IGameProcessHandle? Start(ProcessStartInfo startInfo)
    {
        var startupInfo = new NativeMethods.STARTUPINFO { cb = Marshal.SizeOf<NativeMethods.STARTUPINFO>() };
        // The command line is reparsed by the child; quote the executable path. CreateProcess
        // may mutate the command line buffer in place, so pass a writable StringBuilder.
        var commandLine = new StringBuilder($"\"{startInfo.FileName}\" {startInfo.Arguments}");
        var environment = string.Join('\0', startInfo.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Where(pair => pair.Value is not null).Select(pair => pair.Key + "=" + pair.Value)) + "\0\0";
        var environmentBlock = Marshal.StringToHGlobalUni(environment);
        bool created;
        int error;
        NativeMethods.PROCESS_INFORMATION processInfo;
        try
        {
            created = NativeMethods.CreateProcess(
                null,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                inheritHandles: false,
                NativeMethods.CREATE_SUSPENDED | NativeMethods.CREATE_UNICODE_ENVIRONMENT,
                environmentBlock,
                string.IsNullOrEmpty(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory,
                ref startupInfo,
                out processInfo);
            error = Marshal.GetLastWin32Error();
        }
        finally { Marshal.FreeHGlobal(environmentBlock); }
        if (!created)
        {
            _log?.Warning(
                "CreateProcess failed for a game launch: {Error}",
                new Win32Exception(error).Message);
            return null;
        }

        try
        {
            var tracking = JobTreeTracking.TryCreate(
                processInfo.hProcess, FindGameFolder(processInfo.hProcess, startInfo), _handOffLimit, _log);
            if (NativeMethods.ResumeThread(processInfo.hThread) == uint.MaxValue)
            {
                // Never leave a permanently suspended process behind: kill it and report the
                // launch as failed so the caller cleans up ownership tokens and launch state.
                _log?.Warning(
                    "ResumeThread failed after a game launch: {Error}",
                    new Win32Exception(Marshal.GetLastWin32Error()).Message);
                tracking?.Dispose();
                NativeMethods.TerminateProcess(processInfo.hProcess, 1);
                NativeMethods.CloseHandle(processInfo.hThread);
                NativeMethods.CloseHandle(processInfo.hProcess);
                return null;
            }

            NativeMethods.CloseHandle(processInfo.hThread);
            processInfo.hThread = IntPtr.Zero;
            return new WindowsGameProcessHandle(
                (int)processInfo.dwProcessId, processInfo.hProcess, tracking);
        }
        catch
        {
            if (processInfo.hThread != IntPtr.Zero)
                NativeMethods.CloseHandle(processInfo.hThread);
            NativeMethods.CloseHandle(processInfo.hProcess);
            throw;
        }
    }

    /// <summary>
    /// The working directory the way Windows reports image paths, which differs behind a junction
    /// or a mapped drive. Null when the executable is not inside it; the whole tree counts then.
    /// </summary>
    private static string? FindGameFolder(IntPtr process, ProcessStartInfo startInfo)
    {
        if (string.IsNullOrEmpty(startInfo.WorkingDirectory) || NativeMethods.GetImagePath(process) is not { } image)
            return null;
        var relative = Path.DirectorySeparatorChar + Path.GetRelativePath(startInfo.WorkingDirectory, startInfo.FileName);
        return image.EndsWith(relative, StringComparison.OrdinalIgnoreCase)
            ? image[..^relative.Length] + Path.DirectorySeparatorChar
            : null;
    }

    private sealed class WindowsGameProcessHandle : IGameProcessHandle
    {
        private IntPtr _processHandle;
        private readonly JobTreeTracking? _tracking;
        private readonly SignalWait? _rootWait;

        public WindowsGameProcessHandle(int id, IntPtr processHandle, JobTreeTracking? tracking)
        {
            Id = id;
            _processHandle = processHandle;
            _tracking = tracking;
            // The job is signaled when the whole tree exits; without a job, wait on the
            // root process handle. Both waits run on dedicated threads, so no pool thread
            // is parked for the length of the game session.
            if (tracking is not null)
            {
                Exited = tracking.TreeExited;
            }
            else
            {
                _rootWait = new SignalWait(processHandle);
                Exited = _rootWait.Completion;
            }
        }

        public int Id { get; }
        public Task Exited { get; }

        public void Dispose()
        {
            _rootWait?.Dispose();
            _tracking?.Dispose();
            // The value is exchanged out before closing, so a second Dispose can never
            // close a handle the OS may already have recycled for something else.
            var handle = Interlocked.Exchange(ref _processHandle, IntPtr.Zero);
            if (handle != IntPtr.Zero)
                NativeMethods.CloseHandle(handle);
        }
    }

    /// <summary>
    /// Completes a task when a kernel handle is signaled. The wait runs on a dedicated
    /// background thread instead of a thread-pool worker, so a long game session never
    /// parks a pool thread. Disposing completes the task so callers stop tracking.
    /// </summary>
    private sealed class SignalWait : IDisposable
    {
        private readonly TaskCompletionSource _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread _thread;

        public SignalWait(IntPtr handle)
        {
            _thread = new Thread(() =>
            {
                try
                {
                    NativeMethods.WaitForSingleObject(handle, NativeMethods.INFINITE);
                }
                finally
                {
                    _completion.TrySetResult();
                }
            })
            {
                IsBackground = true,
                Name = "Crimson game process wait"
            };
            _thread.Start();
        }

        public Task Completion => _completion.Task;

        public void Dispose() => _completion.TrySetResult();
    }

    /// <summary>
    /// Owns the job object and its completion port. The port is watched on a dedicated
    /// background thread until the game has exited; that thread also closes both handles,
    /// and disposing only tells it to stop. A dedicated thread is used instead of a
    /// thread-pool worker because a game session can last hours. The job never gets a
    /// kill-on-close limit: releasing the handles must not affect the running game.
    /// </summary>
    private sealed class JobTreeTracking : IDisposable
    {
        private const uint StopMessage = uint.MaxValue;
        private const uint PollMilliseconds = 1000;
        private static readonly TimeSpan s_settleLimit = TimeSpan.FromSeconds(5);
        private readonly IntPtr _jobHandle;
        private readonly IntPtr _portHandle;
        private readonly string? _gameFolder;
        private readonly TimeSpan _handOffLimit;
        private readonly object _sync = new();
        private bool _closed;
        private readonly TaskCompletionSource _treeExited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task TreeExited => _treeExited.Task;

        private JobTreeTracking(IntPtr jobHandle, IntPtr portHandle, string? gameFolder, TimeSpan handOffLimit)
        {
            _jobHandle = jobHandle;
            _portHandle = portHandle;
            _gameFolder = gameFolder;
            _handOffLimit = handOffLimit;
        }

        public static JobTreeTracking? TryCreate(IntPtr processHandle, string? gameFolder, TimeSpan handOffLimit, ILogger? log)
        {
            var job = NativeMethods.CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero || job == NativeMethods.INVALID_HANDLE_VALUE)
                return Abandon(log, "CreateJobObject", Marshal.GetLastWin32Error(), job, IntPtr.Zero);

            var port = IntPtr.Zero;
            try
            {
                port = NativeMethods.CreateIoCompletionPort(
                    NativeMethods.INVALID_HANDLE_VALUE, IntPtr.Zero, UIntPtr.Zero, 1);
                if (port == IntPtr.Zero || port == NativeMethods.INVALID_HANDLE_VALUE)
                    return Abandon(log, "CreateIoCompletionPort", Marshal.GetLastWin32Error(), job, port);

                var association = new NativeMethods.JOBOBJECT_ASSOCIATE_COMPLETION_PORT
                {
                    CompletionKey = job,
                    CompletionPort = port
                };
                var associationSize = Marshal.SizeOf<NativeMethods.JOBOBJECT_ASSOCIATE_COMPLETION_PORT>();
                var associationPtr = Marshal.AllocHGlobal(associationSize);
                try
                {
                    Marshal.StructureToPtr(association, associationPtr, false);
                    if (!NativeMethods.SetInformationJobObject(
                            job,
                            NativeMethods.JobObjectAssociateCompletionPortInformation,
                            associationPtr,
                            (uint)associationSize))
                        return Abandon(log, "SetInformationJobObject", Marshal.GetLastWin32Error(), job, port);
                }
                finally
                {
                    Marshal.FreeHGlobal(associationPtr);
                }

                if (!NativeMethods.AssignProcessToJobObject(job, processHandle))
                    return Abandon(log, "AssignProcessToJobObject", Marshal.GetLastWin32Error(), job, port);

                var tracking = new JobTreeTracking(job, port, gameFolder, handOffLimit);
                tracking.StartWaitThread();
                return tracking;
            }
            catch
            {
                // Any failure past job creation (marshaling, thread start) must not leak
                // handles or leave them owned by a half-built instance.
                if (port != IntPtr.Zero)
                    NativeMethods.CloseHandle(port);
                NativeMethods.CloseHandle(job);
                throw;
            }
        }

        /// <summary>
        /// Releases the handles of a failed setup and reports why tree tracking is off; the
        /// caller falls back to tracking the root process only.
        /// </summary>
        private static JobTreeTracking? Abandon(ILogger? log, string step, int error, IntPtr job, IntPtr port)
        {
            if (port != IntPtr.Zero && port != NativeMethods.INVALID_HANDLE_VALUE)
                NativeMethods.CloseHandle(port);
            if (job != IntPtr.Zero && job != NativeMethods.INVALID_HANDLE_VALUE)
                NativeMethods.CloseHandle(job);
            log?.Warning(
                "Game process tree tracking is unavailable ({Step}: {Error}); falling back to root process tracking",
                step,
                new Win32Exception(error).Message);
            return null;
        }

        private void StartWaitThread()
        {
            var thread = new Thread(WaitForGameExit)
            {
                IsBackground = true,
                Name = "Crimson game process tree wait"
            };
            thread.Start();
        }

        private void WaitForGameExit()
        {
            var elapsed = Stopwatch.StartNew();
            var lastActive = TimeSpan.Zero;
            try
            {
                while (true)
                {
                    // Job notifications deliver the JOB_OBJECT_MSG_* identifier in the
                    // lpNumberOfBytesTransferred field of the completion packet.
                    if (NativeMethods.GetQueuedCompletionStatus(_portHandle, out var messageId, out _, out _,
                            _gameFolder is null ? NativeMethods.INFINITE : PollMilliseconds))
                    {
                        if (messageId is NativeMethods.JOB_OBJECT_MSG_ACTIVE_PROCESS_ZERO or StopMessage) return;
                        continue;
                    }
                    if (Marshal.GetLastWin32Error() != NativeMethods.WAIT_TIMEOUT) return;
                    if (IsGameActive()) { lastActive = elapsed.Elapsed; continue; }
                    // Soon after the start the game may only have handed off to a store client that starts it again.
                    if (elapsed.Elapsed - lastActive >= (lastActive < _handOffLimit ? _handOffLimit : s_settleLimit)) return;
                }
            }
            finally
            {
                lock (_sync)
                {
                    _closed = true;
                    NativeMethods.CloseHandle(_portHandle);
                    NativeMethods.CloseHandle(_jobHandle);
                }
                _treeExited.TrySetResult();
            }
        }

        /// <summary>Whether a process of the tree runs from the game's folder. One that cannot be read counts as the game.</summary>
        private bool IsGameActive()
        {
            if (NativeMethods.GetJobProcessIds(_jobHandle) is not { } ids) return true;
            foreach (var id in ids)
            {
                var process = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, id);
                if (process == IntPtr.Zero)
                {
                    if (Marshal.GetLastWin32Error() == NativeMethods.ERROR_INVALID_PARAMETER) continue; // exited meanwhile
                    return true;
                }
                try
                {
                    if (NativeMethods.GetImagePath(process) is not { } image ||
                        image.StartsWith(_gameFolder!, StringComparison.OrdinalIgnoreCase)) return true;
                }
                finally { NativeMethods.CloseHandle(process); }
            }
            return false;
        }

        public void Dispose()
        {
            lock (_sync)
                if (!_closed) NativeMethods.PostQueuedCompletionStatus(_portHandle, StopMessage, UIntPtr.Zero, IntPtr.Zero);
        }
    }

    private static class NativeMethods
    {
        public const uint CREATE_SUSPENDED = 0x4;
        public const uint CREATE_UNICODE_ENVIRONMENT = 0x400;
        public const uint INFINITE = 0xFFFFFFFF;
        public const uint JOB_OBJECT_MSG_ACTIVE_PROCESS_ZERO = 4;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const int WAIT_TIMEOUT = 258;
        public const int ERROR_INVALID_PARAMETER = 87;
        public const int JobObjectAssociateCompletionPortInformation = 7;
        private const int JobObjectBasicProcessIdList = 3;
        private const int MaximumJobProcesses = 1024;
        private const int ImagePathCapacity = 32768;
        public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool CreateProcess(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool inheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(
            IntPtr hJob, int jobObjectInformationClass, IntPtr lpJobObjectInformation, uint cbJobObjectInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr CreateIoCompletionPort(
            IntPtr fileHandle, IntPtr existingCompletionPort, UIntPtr completionKey, uint numberOfConcurrentThreads);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetQueuedCompletionStatus(
            IntPtr completionPort,
            out uint lpNumberOfBytesTransferred,
            out UIntPtr lpCompletionKey,
            out IntPtr lpOverlapped,
            uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool PostQueuedCompletionStatus(
            IntPtr completionPort, uint dwNumberOfBytesTransferred, UIntPtr dwCompletionKey, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(
            IntPtr hJob, int jobObjectInformationClass, IntPtr lpJobObjectInformation, uint cbJobObjectInformation,
            IntPtr lpReturnLength);

        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, [Out] char[] lpExeName, ref int lpdwSize);

        public static string? GetImagePath(IntPtr process)
        {
            var buffer = new char[ImagePathCapacity];
            var length = buffer.Length;
            return QueryFullProcessImageName(process, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
        }

        /// <summary>Null when the list could not be read completely.</summary>
        public static uint[]? GetJobProcessIds(IntPtr job)
        {
            // JOBOBJECT_BASIC_PROCESS_ID_LIST: two DWORD counts, then pointer-sized process IDs.
            const int header = 2 * sizeof(uint);
            var size = header + MaximumJobProcesses * IntPtr.Size;
            var list = Marshal.AllocHGlobal(size);
            try
            {
                if (!QueryInformationJobObject(job, JobObjectBasicProcessIdList, list, (uint)size, IntPtr.Zero)) return null;
                var ids = new uint[Marshal.ReadInt32(list, sizeof(uint))];
                for (var index = 0; index < ids.Length; index++)
                    ids[index] = (uint)Marshal.ReadIntPtr(list, header + index * IntPtr.Size);
                return ids;
            }
            finally { Marshal.FreeHGlobal(list); }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFO
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_ASSOCIATE_COMPLETION_PORT
        {
            public IntPtr CompletionKey;
            public IntPtr CompletionPort;
        }
    }
}
