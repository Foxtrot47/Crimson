using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Resources;
using Serilog;

namespace Crimson.Providers.Ea;

public sealed class EaRuntime(EaClientSecrets client, ILogger log) : IEaRuntime
{
    private static readonly TimeSpan s_startLimit = TimeSpan.FromSeconds(30);

    /// <summary>A Battlelog launch counts as started once the game itself is up; the helper gives up on its own before this.</summary>
    private static readonly TimeSpan s_connectLimit = TimeSpan.FromMinutes(3);
    internal const string HostArgument = "--ea-session-host";
    internal const string HostEventName = @"Local\Crimson.Ea.SessionHost";
    public bool HasActiveSession => IsHostRunning();
    public bool CanStart(EaTitle title) => !title.ExchangesLicense || client.LicenseKey is not null;

    /// <summary>Whether an EA session host, which runs from a copy of Crimson's executable, is alive in this session.</summary>
    internal static bool IsHostRunning()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(HostEventName, out var marker)) return false;
            marker.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }
    public async Task<IEaRunningGame> StartAsync(EaSession session, EaOffer offer, EaInstalledGame installed, string? battlelogArguments,
        CancellationToken ct)
    {
        var helper = Path.Combine(AppContext.BaseDirectory, "EADesktop.exe");
        if (!File.Exists(helper)) throw new EaLaunchException(UiStrings.EaLaunchFailed);
        var start = new ProcessStartInfo(helper)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = AppContext.BaseDirectory
        };
        start.ArgumentList.Add(HostArgument);
        var process = Process.Start(start) ?? throw new EaLaunchException(UiStrings.EaLaunchFailed);
        try
        {
            var request = new EaHostRequest(session.Identity.UserId, offer.OfferId, battlelogArguments);
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, EaHostJsonContext.Default.EaHostRequest).AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
            var ready = await ReadStatusAsync(process, log, ct);
            if (ready != EaHostStatus.Ready) throw Failure(ready, log);
            ct.ThrowIfCancellationRequested();
            // From here on the account dialog may close: the game is about to start and stays supervised.
            await process.StandardInput.WriteLineAsync("launch");
            await process.StandardInput.FlushAsync();
            var started = await ReadStatusAsync(process, log).WaitAsync(battlelogArguments is null ? s_startLimit : s_connectLimit);
            if (started != EaHostStatus.Started) throw Failure(started, log);
            process.StandardInput.Close();
            return new Running(process, log);
        }
        catch
        {
            Stop(process, log);
            process.Dispose();
            throw;
        }
    }

    /// <summary>The helper's next status. Sign-ins it refused are logged on the way: the name is what a title's entry needs to go online.</summary>
    private static async Task<string?> ReadStatusAsync(Process helper, ILogger log, CancellationToken ct = default)
    {
        while (true)
        {
            var status = await helper.StandardOutput.ReadLineAsync(ct);
            if (!EaHostStatus.TryParseRefused(status, out var client)) return status;
            log.Warning("EA game asked to sign in with the unlisted client {ClientId}", client);
        }
    }

    /// <summary>
    /// Ends a helper whose launch failed, with anything it started. Left alone after a timeout it would run a game Crimson does not
    /// track and block every later launch.
    /// </summary>
    private static void Stop(Process helper, ILogger log)
    {
        try { helper.Kill(entireProcessTree: true); }
        catch (Exception error) when (error is AggregateException or Win32Exception or InvalidOperationException)
        {
            log.Warning("EA session host could not be stopped completely ({ErrorType})", error.GetType().Name);
        }
    }
    internal static HttpClientHandler CreateApiHandler() => new()
    { AllowAutoRedirect = false, UseCookies = false, SslProtocols = SslProtocols.Tls12 };

    /// <summary>Maps the helper's failure report to a localized message; only the stage and error type name are logged.</summary>
    internal static EaLaunchException Failure(string? status, ILogger log)
    {
        if (!EaHostStatus.TryParseFailure(status, out var reason, out var stage, out var errorType))
        {
            log.Warning("EA session host stopped without reporting a result");
            return new EaLaunchException(UiStrings.EaLaunchFailed);
        }
        log.Warning("EA session host {Stage} failed: {Reason} ({ErrorType})", stage, reason, errorType);
        return new EaLaunchException(reason switch
        {
            EaHostFailure.Conflict => UiStrings.EaCloseRunningClients,
            EaHostFailure.Account => UiStrings.EaReconnectAccount,
            EaHostFailure.Network => UiStrings.EaServiceUnreachable,
            EaHostFailure.License => UiStrings.EaLicenseUnavailable,
            EaHostFailure.Permission => UiStrings.EaLaunchAccessDenied,
            EaHostFailure.StartTimeout => UiStrings.UbisoftGameRegistrationTimedOut,
            EaHostFailure.Connection => UiStrings.UbisoftGameConnectionFailed,
            EaHostFailure.Server => UiStrings.EaServerDidNotRespond,
            _ => UiStrings.EaLaunchFailed
        });
    }

    private sealed class Running : IEaRunningGame
    {
        private readonly Process _process;
        private readonly ILogger _log;
        public Task Completion { get; }
        public Running(Process process, ILogger log) { _process = process; _log = log; Completion = ObserveAsync(); }
        private async Task ObserveAsync()
        {
            var result = await ReadStatusAsync(_process, _log);
            await _process.WaitForExitAsync();
            if (result != EaHostStatus.Finished) throw Failure(result, _log);
            if (_process.ExitCode != 0)
            {
                _log.Warning("EA session host exited with code {ExitCode} after the game finished", _process.ExitCode);
                throw new EaLaunchException(UiStrings.EaLaunchFailed);
            }
        }
        public ValueTask DisposeAsync() { _process.Dispose(); return ValueTask.CompletedTask; }
    }
}

/// <summary>Why the session host failed, reported over its standard output.</summary>
internal enum EaHostFailure { Generic, Conflict, Account, Network, License, Permission, StartTimeout, Connection, Server }

/// <summary>
/// The session host's line protocol on standard output: <c>ready</c>, <c>started</c> and <c>finished</c>, or
/// <c>failed:&lt;reason&gt;:&lt;stage&gt;:&lt;error type&gt;</c>, with any number of <c>refused:&lt;OAuth client&gt;</c> in between.
/// It never carries messages, tokens or account data.
/// </summary>
internal static class EaHostStatus
{
    public const string Ready = "ready";
    public const string Started = "started";
    public const string Finished = "finished";
    private const string FailedPrefix = "failed:";
    private const string RefusedPrefix = "refused:";
    public static string Refused(string client) => RefusedPrefix + client;
    public static bool TryParseRefused(string? status, out string client)
    {
        client = status is not null && status.StartsWith(RefusedPrefix, StringComparison.Ordinal) ? status[RefusedPrefix.Length..] : "";
        return client.Length > 0;
    }
    /// <summary>Whether a client name, which comes from the game, is safe to put on a status line and in the log.</summary>
    public static bool IsClientName(string value) => IsName(value.Replace('-', '_').Replace('.', '_'));
    public static string Failed(EaHostFailure reason, string stage, string errorType) => FailedPrefix + reason + ":" + stage + ":" + errorType;
    public static bool TryParseFailure(string? status, out EaHostFailure reason, out string stage, out string errorType)
    {
        reason = EaHostFailure.Generic;
        stage = errorType = "";
        if (status is null || !status.StartsWith(FailedPrefix, StringComparison.Ordinal)) return false;
        var parts = status[FailedPrefix.Length..].Split(':');
        if (parts.Length != 3 || !Enum.TryParse(parts[0], out reason) || !Enum.IsDefined(reason) ||
            !IsName(parts[1]) || !IsName(parts[2])) return false;
        stage = parts[1];
        errorType = parts[2];
        return true;
    }
    private static bool IsName(string value) =>
        value.Length is > 0 and <= 128 && value.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');
}

/// <summary>Sent over the helper's standard input, never its command line: the arguments can carry join credentials.</summary>
internal sealed record EaHostRequest(string AccountId, string OfferId, string? BattlelogArguments);
[JsonSerializable(typeof(EaHostRequest))]
internal sealed partial class EaHostJsonContext : JsonSerializerContext;
