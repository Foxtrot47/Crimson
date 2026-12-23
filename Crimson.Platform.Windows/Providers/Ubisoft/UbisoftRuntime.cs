using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Providers.Ubisoft.Protocol;
using Crimson.Resources;
using Microsoft.Win32.SafeHandles;
using Serilog;
using static Crimson.Providers.Ubisoft.Protocol.UbisoftWire;

namespace Crimson.Providers.Ubisoft;

public sealed class UbisoftRuntime(UbisoftApi api, IUbisoftTickets tickets, UbisoftActivationCache activations, ILogger log,
    string providerRoot) : IUbisoftRuntime
{
    public async Task<IUbisoftRunningGame> Start(UbisoftSession session, UbisoftLaunchPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(plan.Executable)) throw new UbisoftLaunchException(UiStrings.UbisoftLaunchExecutableMissing);
        UbisoftAccount account;
        UbisoftPcSession pc;
        try
        {
            var profile = await api.Get(session, "/v3/users/me", token);
            if (!profile.TryGetProperty("userId", out var user) || user.GetString() != session.UserId)
                throw new UbisoftLaunchException(UiStrings.UbisoftReconnectAccount);
            account = UbisoftAccount.FromProfile(session.UserId, profile);
            pc = await tickets.GetPcSession(session.Ticket, session.SessionId, plan.ProductId, token);
        }
        catch (Exception error) when (plan.OfflineSession is not null && IsUnreachable(error, token))
        {
            // Ubisoft Connect's offline mode: the game starts from the stored sign-in and cached ownership.
            log.Information("Ubisoft is unreachable ({ErrorType}); starting product {ProductId} offline",
                error.GetType().Name, plan.ProductId);
            account = UbisoftAccount.FromSession(session);
            pc = plan.OfflineSession;
        }
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(plan.SaveDirectory);
        var protocol = new UbisoftGameSession(session, plan, pc, account, tickets, activations);
        var running = new Running(api, log, session, plan.ProductId, protocol, pc.Offline, Path.GetFullPath(providerRoot), token);
        try { running.Start(plan); return running; }
        catch { await running.DisposeAsync(); throw; }
    }

    /// <summary>
    /// No answer from Ubisoft at all: a transport failure or a timeout. An HTTP status or a refused Demux sign-in
    /// means Ubisoft answered, so the launch fails instead of going offline.
    /// </summary>
    internal static bool IsUnreachable(Exception error, CancellationToken token) => error switch
    {
        HttpRequestException { StatusCode: null } => true,
        UbisoftDemuxException { Reason: UbisoftDemuxFailure.Closed or UbisoftDemuxFailure.Timeout, AuthenticationFailed: false } => true,
        OperationCanceledException => !token.IsCancellationRequested,
        _ => false
    };

    private sealed class Running : IUbisoftRunningGame
    {
        private readonly UbisoftApi _api;
        private readonly ILogger _log;
        private readonly UbisoftSession _login;
        private readonly uint _productId;
        private readonly UbisoftGameSession _protocol;
        private readonly bool _offline;
        private readonly string _root;
        private readonly CancellationTokenSource _stop;
        private readonly ConcurrentDictionary<NamedPipeServerStream, byte> _pipes = new();
        private readonly ConcurrentDictionary<int, Process> _registered = new();
        private readonly ConcurrentBag<Task> _workers = [];
        private readonly UbisoftProcess _startup = new();
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _executable = "";
        private string _installRoot = "";
        private int _activeGeneration;
        private int _disposed;
        private int _connections;
        private Task? _heartbeat;
        private bool _playSessionStarted;
        public Task Completion => _done.Task;
        internal Running(UbisoftApi api, ILogger log, UbisoftSession login, uint productId,
            UbisoftGameSession protocol, bool offline, string root, CancellationToken token)
        { _api = api; _log = log; _login = login; _productId = productId; _protocol = protocol; _offline = offline; _root = root; _stop = CancellationTokenSource.CreateLinkedTokenSource(token); }
        internal void Start(UbisoftLaunchPlan plan)
        {
            _executable = Path.GetFullPath(plan.Executable);
            _installRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.InstallPath));
            // The game registers directly because UbisoftProcess supplies the starter's environment; nothing opens game_start.
            string[] names = ["uplay_api_process_ipc_pipe_", "uplay_ipc_pipe_", "uplay_aux_ipc_pipe_",
                "uplay_service_ipc_pipe_", "upc_api_process_ipc_pipe_standard", "uplay_protocol_ipc_pipe_", "uplay_overlay_ipc_pipe_",
                "orbit_ipc_pipe_", "uplay_crash_reporter_ipc_pipe_"];
            var prefix = $"terminal_{Process.GetCurrentProcess().SessionId}_";
            // Reserve every pipe before starting the game. FirstPipeInstance rejects conflicts with Connect or another Crimson instance.
            var listeners = names.Select(name => (Name: name, Pipe: CreatePipe(prefix + name, true))).ToList();
            foreach (var (name, pipe) in listeners) _workers.Add(Accept(name, prefix + name, pipe));
            _stop.Token.ThrowIfCancellationRequested();
            _startup.Start(plan.Executable, plan.Arguments, plan.WorkingDirectory);
            _workers.Add(WatchStartup());
            // Offline there is no play session to report.
            if (!_offline) _heartbeat = Heartbeat();
            _log.Information("Ubisoft runtime bridge started for product {ProductId}{Mode}", _productId, _offline ? " offline" : "");
        }
        private NamedPipeServerStream CreatePipe(string name, bool first)
        {
            var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
            if (first) options |= PipeOptions.FirstPipeInstance;
            // R2 SDK games hold about 20 uplay_ipc connections open at once.
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, options, 65536, 65536);
            _pipes.TryAdd(pipe, 0);
            return pipe;
        }

        /// <summary>The session carries account identity and a uplay_pc ticket, so only the game's own processes
        /// under this installation may connect.</summary>
        private bool IsAllowedClient(string kind, NamedPipeServerStream pipe)
        {
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)) return false;
            if (IsOwnedProcess((int)pid)) return true;
            _log.Warning("Ubisoft runtime refused a {Pipe} client: pid {Pid} ({Image})", kind, pid,
                ImagePath((int)pid, new char[ImagePathCapacity]) ?? "unreadable");
            return false;
        }
        private async Task Accept(string kind, string name, NamedPipeServerStream pipe)
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(_stop.Token);
                    if (!IsAllowedClient(kind, pipe))
                    {
                        _pipes.TryRemove(pipe, out _);
                        pipe.Dispose();
                        pipe = CreatePipe(name, false);
                        continue;
                    }
                    Interlocked.Increment(ref _connections);
                    _workers.Add(Handle(kind, pipe));
                    pipe = CreatePipe(name, false);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
            catch (Exception error) { Fail("Pipe listener", error); }
            finally { _pipes.TryRemove(pipe, out _); pipe.Dispose(); }
        }
        private async Task Handle(string kind, NamedPipeServerStream pipe)
        {
            try
            {
                if (kind == "uplay_service_ipc_pipe_") await ServeStatistics(pipe);
                else await ServeRequests(kind, pipe);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
            catch (IOException) { } // the starter and SDK routinely disconnect and reconnect
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or
                ArgumentException or OverflowException)
            {
                // A malformed or unsupported frame belongs to this connection only; the game can open another.
                _log.Warning("Ubisoft runtime ignored an invalid {Pipe} frame ({ErrorType})", kind, error.GetType().Name);
            }
            catch (Exception error) { Fail(kind, error); }
            finally { _pipes.TryRemove(pipe, out _); pipe.Dispose(); }
        }
        private async Task ServeStatistics(NamedPipeServerStream pipe)
        {
            var hwscore = Path.Combine(_root, "statistics", "hwscore");
            Directory.CreateDirectory(Path.GetDirectoryName(hwscore)!);
            await WriteFrame(pipe, Bytes(3, Message(Integer(1, 1), Bytes(3, Text(1, hwscore.Replace('\\', '/'))))), _stop.Token);
            var buffer = new byte[65536];
            while (await pipe.ReadAsync(buffer, _stop.Token) != 0) { } // cache sink, no credentials or bodies logged
        }
        private async Task ServeRequests(string kind, NamedPipeServerStream pipe)
        {
            while (!_stop.IsCancellationRequested && pipe.IsConnected)
            {
                var response = await Respond(kind, await ReadFrame(pipe, _stop.Token));
                if (response is not null) await WriteFrame(pipe, response, _stop.Token);
                // Unimplemented auxiliary traffic is drained, never replayed from a capture.
            }
        }
        private async Task<byte[]?> Respond(string kind, byte[] request)
        {
            switch (kind)
            {
                case "uplay_api_process_ipc_pipe_": return RegisterGameProcess(request);
                case "uplay_ipc_pipe_": return _protocol.SessionResponse(request);
                case "uplay_aux_ipc_pipe_":
                    try { return await _protocol.AuxResponse(request, (uint)Environment.ProcessId, _stop.Token); }
                    catch (IOException) { throw new InvalidOperationException("Live activation transport failed."); }
                default: return null;
            }
        }
        private byte[] RegisterGameProcess(byte[] request)
        {
            var process = Read(Read(request).Data(2));
            if (process.Number(1) != _productId || process.Number(2) == 0) throw new InvalidDataException("Invalid game process registration.");
            RegisterProcess(checked((int)process.Number(2)));
            return UbisoftGameSession.ProcessResponse();
        }
        private void RegisterProcess(int pid)
        {
            var process = Process.GetProcessById(pid); // retain a handle before the starter exits
            if (!IsOwnedProcess(pid) || _registered.Count >= 16)
            {
                process.Dispose();
                throw new InvalidDataException("The registering process does not belong to this installation.");
            }
            _registered[pid] = process;
            _ = process.Handle;
            var generation = Interlocked.Increment(ref _activeGeneration);
            _log.Information("Ubisoft game process {Pid} registered", pid);
            _workers.Add(WatchActive(process, generation));
        }

        /// <summary>
        /// EasyAntiCheat strips memory-read access from handles to the game it protects, so the image path is read with
        /// limited query access, never through <see cref="Process.MainModule"/>.
        /// </summary>
        private bool IsOwnedProcess(int pid, char[]? buffer = null)
        {
            if (!ProcessIdToSessionId((uint)pid, out var session) || session != CurrentSession) return false;
            if (ImagePath(pid, buffer ?? new char[ImagePathCapacity]) is not { } image) return false;
            try
            {
                var full = Path.GetFullPath(image);
                return string.Equals(full, _executable, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(_installRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
            {
                return false;
            }
        }

        private static string? ImagePath(int pid, char[] buffer)
        {
            using var handle = OpenProcess(QueryLimitedInformation, false, (uint)pid);
            if (handle.IsInvalid) return null;
            var length = buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
        }

        /// <summary>Whether any process of this installation still runs in this session, such as EAC.exe or the game it starts.</summary>
        private bool InstallationRunning()
        {
            var buffer = new char[ImagePathCapacity];
            var running = false;
            foreach (var process in Process.GetProcesses())
            {
                using (process) running = running || IsOwnedProcess(process.Id, buffer);
            }
            return running;
        }

        /// <summary>Ends every process this runtime started when the bridge can no longer serve it.</summary>
        private void TerminateOwnedProcesses()
        {
            _startup.Terminate();
            foreach (var process in _registered.Values)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or
                    System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { }
            }
        }

        private async Task WatchActive(Process process, int generation)
        {
            using (process)
            {
                try
                {
                    await process.WaitForExitAsync(_stop.Token);
                    _log.Information("Ubisoft game process {Pid} exited ({ExitCode})", process.Id, process.ExitCode);
                    // The registering process hands off to EAC.exe, which starts the protected game; that game registers
                    // again once EAC is up. Serve until it does or until no process of the installation remains.
                    await Task.Delay(TimeSpan.FromSeconds(15), _stop.Token);
                    while (generation == Volatile.Read(ref _activeGeneration) && InstallationRunning())
                        await Task.Delay(TimeSpan.FromSeconds(2), _stop.Token);
                    if (generation == Volatile.Read(ref _activeGeneration)) _done.TrySetResult();
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
                catch (Exception error) { Fail("Process monitoring", error); }
                finally { _registered.TryRemove(process.Id, out _); }
            }
        }
        private async Task WatchStartup()
        {
            try
            {
                var exit = _startup.WaitForExit(_stop.Token);
                await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(90), _stop.Token));
                if (exit.IsCompleted) await Task.Delay(TimeSpan.FromSeconds(45), _stop.Token);
                if (Volatile.Read(ref _activeGeneration) == 0)
                {
                    // A game built for the pre-2013 launcher never talks to this runtime and waits forever.
                    if (Volatile.Read(ref _connections) == 0)
                    {
                        _startup.Terminate();
                        FailWith(UiStrings.UbisoftLegacyLauncherRequired);
                        return;
                    }
                    Fail("Game registration", new TimeoutException(), UiStrings.UbisoftGameRegistrationTimedOut);
                }
                await exit;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception error) { Fail("Startup monitoring", error); }
        }
        private async Task Heartbeat()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    try { await _api.PlaySession(_login, _productId, false, _stop.Token); _playSessionStarted = true; }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                    catch (Exception error) { _log.Warning("Ubisoft play-session refresh failed ({ErrorType})", error.GetType().Name); }
                    await Task.Delay(TimeSpan.FromSeconds(330), _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }
        private void FailWith(string message)
        {
            _log.Warning("Ubisoft runtime stopped: {Reason}", message);
            TerminateOwnedProcesses();
            _done.TrySetException(new UbisoftLaunchException(message));
        }
        private void Fail(string stage, Exception error, string? message = null)
        {
            var reason = error is UbisoftActivationException activation ? activation.Result.ToString() : error.GetType().Name;
            _log.Warning("Ubisoft runtime {Stage} failed: {Reason}", stage, reason);
            TerminateOwnedProcesses();
            message ??= error switch
            {
                UbisoftActivationException { Result: UbisoftActivationResult.ExceededActivations } => UiStrings.UbisoftActivationLimitReached,
                UbisoftActivationException => UiStrings.UbisoftActivationFailed,
                UbisoftLaunchException launch => launch.Message,
                _ => UiStrings.UbisoftGameConnectionFailed
            };
            _done.TrySetException(new UbisoftLaunchException(message));
        }
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // A normal game exit completes _done; any other teardown must not leave the game attached to a dead bridge.
            if (!_done.Task.IsCompleted) TerminateOwnedProcesses();
            _stop.Cancel();
            foreach (var pipe in _pipes.Keys) pipe.Dispose();
            await DrainWorkersAsync();
            if (_heartbeat is not null) await _heartbeat;
            if (_playSessionStarted)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await _api.PlaySession(_login, _productId, true, timeout.Token); }
                catch (Exception error) { _log.Warning("Ubisoft play-session cleanup failed ({ErrorType})", error.GetType().Name); }
            }
            _startup.Dispose();
            _stop.Dispose();
            _done.TrySetResult();
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
        private const uint QueryLimitedInformation = 0x1000;
        private const int ImagePathCapacity = 32768;
        private static readonly uint CurrentSession = (uint)Process.GetCurrentProcess().SessionId;
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, char[] name, ref int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

        /// <summary>Listeners can add handlers while the snapshot is awaited; repeat until the bag stops growing.</summary>
        private async Task DrainWorkersAsync()
        {
            while (true)
            {
                var snapshot = _workers.ToArray();
                try { await Task.WhenAll(snapshot); } catch (Exception) { }
                if (_workers.Count == snapshot.Length) return;
            }
        }
    }
}
