using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Utils;
using Crimson.WinUI.Core;

namespace Crimson.Providers.Ea;

internal static class EaSessionHost
{
    private static readonly TimeSpan s_startupLimit = TimeSpan.FromMinutes(2);
    private const int MaximumCommandLength = 64 * 1024;
    private sealed class EaJoinException() : Exception("The game crashed while joining a server.");
    public static int Run() => RunAsync().GetAwaiter().GetResult();
    private static async Task<int> RunAsync()
    {
        EaLsxServer? lsx = null;
        EaProcessOwnership? started = null;
        var stage = "request";
        using var startup = new CancellationTokenSource(s_startupLimit);
        try
        {
            var line = await ReadCommand(startup.Token);
            var request = JsonSerializer.Deserialize(line, EaHostJsonContext.Default.EaHostRequest)
                ?? throw new InvalidDataException("Missing EA launch request.");
            using var sessionMarker = new EventWaitHandle(false, EventResetMode.ManualReset, EaRuntime.HostEventName, out var created);
            if (!created || HasConflictingProcesses())
            {
                await Status(EaHostStatus.Failed(EaHostFailure.Conflict, stage, "RunningClient"));
                return 1;
            }
            stage = "session";
            var root = ProviderDataPaths.ForProvider(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Crimson"), "ea");
            var protector = WindowsCredentialProtector.ForCurrentUser();
            using var http = new HttpClient(EaRuntime.CreateApiHandler()) { Timeout = TimeSpan.FromSeconds(60) };
            var api = new EaApi(http);
            var machine = new EaMachineProbe();
            var sessions = new EaSessionStore(root, protector);
            var client = EaBundledClient.Load();
            var auth = new EaAuthentication(api, sessions, client, machine);
            await auth.CheckAuthStatus();
            var session = await auth.RequireSession(startup.Token);
            RequireAccount(session, request.AccountId);
            stage = "catalog";
            var catalog = new EaCatalog(auth, api, root, protector);
            var offer = await catalog.RequireOffer(new GameId("ea", request.OfferId).ToString(), startup.Token);
            var store = new EaInstalledStore(root);
            await store.Load(startup.Token);
            var installed = store.Find(offer.OfferId) ?? throw new InvalidDataException("EA installation is unavailable.");
            var plan = EaLaunch.Resolve(offer, installed, request.BattlelogArguments);
            stage = "license";
            var licenses = new EaLicenseService(http, machine, protector, root, client.LicenseKey);
            var licenseRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Electronic Arts", "EA Services", "License");
            await licenses.Install(session, plan.Title, licenseRoot, startup.Token);
            stage = "sdk";
            var ownership = new EaProcessOwnership(plan.InstallPath);
            if (plan.Title.UsesSdk)
            {
                async Task<EaSession> Current(CancellationToken ct)
                {
                    // The app can disconnect or switch accounts while the independent game helper is running.
                    RequireAccount(await sessions.Load(ct), request.AccountId);
                    return await auth.RequireSession(ct);
                }
                var services = CreateSdkServices(api, licenses, plan.Title, licenseRoot, Current);
                lsx = new EaLsxServer(session, offer, installed, plan.ContentIds, services, ownership.IsOwnedConnection);
            }
            await Status(EaHostStatus.Ready);
            stage = "launch";
            if (await ReadCommand(startup.Token) != "launch") return 1;
            RequireAccount(await sessions.Load(startup.Token), request.AccountId);
            var battlelog = request.BattlelogArguments is null ? null : plan.Title.Battlelog;
            var lingers = battlelog is { LauncherOutlivesGame: true };
            // One left over from an earlier session would still hold its port and keep the new one from starting.
            if (lingers) ownership.TerminateAll();
            using var game = new WindowsGameProcessLauncher().Start(CreateStartInfo(plan)) ?? throw new IOException("EA game process could not start.");
            started = ownership;
            var appeared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watch = plan.Title.Processes.Count > 0
                ? Watch(plan.Title.Processes, ownership, lingers ? Task.CompletedTask : game.Exited, appeared) : null;
            var completion = watch ?? game.Exited;
            if (battlelog is not null)
            {
                stage = "connect";
                await WaitForGame(lsx?.GameConnected ?? appeared.Task, completion, lsx?.Completion);
            }
            await Status(EaHostStatus.Started);
            stage = "game";
            if (lsx is not null && await Task.WhenAny(completion, lsx.Completion) != completion)
            {
                stage = "bridge";
                await lsx.Completion;
                throw new IOException("The EA SDK server stopped.");
            }
            await completion;
            if (battlelog is { ServersFailJoins: true } && watch is not null && (await watch).CrashedEarly) throw new EaJoinException();
            if (lingers) ownership.TerminateAll();
            await Status(EaHostStatus.Finished);
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Without this helper the game has no SDK server and the app no longer sees a session; never leave it running.
            started?.TerminateAll();
            await Status(EaHostStatus.Failed(Classify(error, stage, startup.IsCancellationRequested), stage, error.GetType().Name));
            return 1;
        }
        finally { if (lsx is not null) await lsx.DisposeAsync(); }
    }
    private static EaSdkServices CreateSdkServices(EaApi api, EaLicenseService licenses, EaTitle title, string licenseRoot,
        Func<CancellationToken, Task<EaSession>> currentSession) =>
        new(async (clientId, ct) => await api.GetGameAuthCode(await currentSession(ct), clientId, ct),
            title.ExchangesLicense
                ? async (ticket, ct) => await licenses.Exchange(await currentSession(ct), title, ticket, licenseRoot, ct) : null);
    private static ProcessStartInfo CreateStartInfo(EaLaunchPlan plan)
    {
        var info = new ProcessStartInfo(plan.Executable, plan.Arguments)
        { UseShellExecute = false, WorkingDirectory = plan.InstallPath };
        var launchCode = EaLaunch.RunToPlayCode(DateOnly.FromDateTime(DateTime.UtcNow));
        info.Environment["EARtPLaunchCode"] = launchCode;
        info.Environment["ContentId"] = plan.Title.ContentId;
        // Without a launch code this DRM hands the launch to the EA app and exits.
        if (plan.Title.MachineBinding == EaMachineBinding.AccessDrm) info.Environment["EALaunchCode"] = launchCode;
        return info;
    }
    private static void RequireAccount(EaSession? session, string accountId)
    {
        if (session?.Identity.UserId != accountId) throw new EaAuthException("The EA account changed.");
    }
    private static EaHostFailure Classify(Exception error, string stage, bool startupExpired) => error switch
    {
        SocketException when stage == "sdk" => EaHostFailure.Conflict, // ports 3216/3217 are held by another EA client
        _ when stage == "bridge" => EaHostFailure.Connection,
        EaJoinException => EaHostFailure.Server,
        EaAuthException or EaApiException { RequiresSignIn: true } => EaHostFailure.Account,
        UnauthorizedAccessException => EaHostFailure.Permission,
        TimeoutException when stage is "game" or "connect" => EaHostFailure.StartTimeout,
        HttpRequestException { StatusCode: null } or SocketException => EaHostFailure.Network,
        OperationCanceledException when !startupExpired && stage != "game" => EaHostFailure.Network, // HTTP timeout
        EaApiException or InvalidDataException when stage == "license" => EaHostFailure.License,
        _ => EaHostFailure.Generic
    };
    private static bool HasConflictingProcesses()
    {
        foreach (var name in EaTitles.All.SelectMany(title => title.Processes).Concat((string[])["EADesktop", "Origin", "EAAntiCheat.GameServiceLauncher"]).Distinct())
        {
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                    if (process.Id != Environment.ProcessId) return true;
        }
        return false;
    }

    /// <summary>Battlelog is told the launch worked only when the game is really up.</summary>
    private static async Task WaitForGame(Task ready, Task completion, Task? bridge)
    {
        if (await Task.WhenAny(bridge is null ? [ready, completion] : [ready, completion, bridge]) == ready) return;
        if (completion.IsCompleted) await completion;
        throw new IOException("The EA game ended before it connected.");
    }

    /// <summary>
    /// A launcher or activation tool starts the game and exits. The game must appear within two minutes once the launcher is gone; a
    /// launcher still waiting on a first-run or elevation prompt keeps the session alive.
    /// </summary>
    internal static async Task<EaGameExit> Watch(IReadOnlyList<string> names, EaProcessOwnership ownership, Task launcherExited, TaskCompletionSource appeared)
    {
        using var game = new EaGameExitProbe();
        var started = Stopwatch.StartNew();
        var lastActive = TimeSpan.Zero;
        var seen = false;
        while (true)
        {
            var active = false;
            foreach (var process in names.SelectMany(Process.GetProcessesByName))
            {
                using (process)
                {
                    if (!ownership.MayBeOwned(process.Id)) continue;
                    active = true;
                    game.Follow(process.Id);
                }
            }
            seen |= active;
            if (active) appeared.TrySetResult();
            if (active || !launcherExited.IsCompleted) lastActive = started.Elapsed;
            var idle = started.Elapsed - lastActive;
            if (seen && !active && idle >= TimeSpan.FromSeconds(5)) return game.Result;
            if (!seen && idle > s_startupLimit) throw new TimeoutException("The EA game did not start.");
            await Task.Delay(500);
        }
    }

    /// <param name="Code">Null when Windows did not let the helper read it.</param>
    internal readonly record struct EaGameExit(int? Code, TimeSpan Lifetime)
    {
        private const int AccessViolation = unchecked((int)0xC0000005);
        private static readonly TimeSpan s_joining = TimeSpan.FromMinutes(2);

        /// <summary>A crash soon after the start, while the game is still joining; one in a running match comes later.</summary>
        public bool CrashedEarly => Code == AccessViolation && Lifetime < s_joining;
    }

    /// <summary>Keeps a handle to the first game process, because its exit code is gone once every handle is closed.</summary>
    private sealed class EaGameExitProbe : IDisposable
    {
        private Process? _process;

        public void Follow(int id)
        {
            if (_process is not null) return;
            try
            {
                _process = Process.GetProcessById(id);
                _ = _process.SafeHandle;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        public EaGameExit Result
        {
            get
            {
                try { return _process is { HasExited: true } ? new(_process.ExitCode, _process.ExitTime - _process.StartTime) : default; }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return default; }
            }
        }

        public void Dispose() => _process?.Dispose();
    }

    /// <summary>Console input reads synchronously and ignores tokens, so the read runs aside and only the wait is bounded.</summary>
    private static Task<string> ReadCommand(CancellationToken ct) => Task.Run(() =>
    {
        var line = new System.Text.StringBuilder();
        int value;
        while ((value = Console.In.Read()) >= 0)
        {
            if (value == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length >= MaximumCommandLength) throw new InvalidDataException("The EA helper request is too large.");
            line.Append((char)value);
        }
        throw new EndOfStreamException();
    }, CancellationToken.None).WaitAsync(ct);
    private static async Task Status(string value)
    {
        try { await Console.Out.WriteLineAsync(value); await Console.Out.FlushAsync(); }
        catch (IOException) { }
    }
}
