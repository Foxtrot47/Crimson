using Crimson.Utils;
using System;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Serilog;

namespace Crimson.Providers.Ubisoft;

public interface IUbisoftSessionStore
{
    Task<UbisoftSession?> Load(CancellationToken token);
    Task Save(UbisoftSession session, CancellationToken token);
    Task Delete();
}

public sealed class UbisoftSessionStore(string providerRoot, ICredentialProtector protector) : IUbisoftSessionStore
{
    private readonly string _file = Path.Combine(providerRoot, "session.dat");
    public async Task<UbisoftSession?> Load(CancellationToken token)
    {
        if (!File.Exists(_file)) return null;
        try
        {
            return JsonSerializer.Deserialize(
                protector.Unprotect(await File.ReadAllTextAsync(_file, token)),
                CrimsonJsonContext.Default.UbisoftSession);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException or JsonException
            or FormatException or ArgumentException)
        {
            return null;
        }
    }
    public async Task Save(UbisoftSession session, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var temporary = _file + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, protector.Protect(JsonSerializer.Serialize(session, CrimsonJsonContext.Default.UbisoftSession)), token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, _file, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    public Task Delete()
    {
        if (File.Exists(_file)) File.Delete(_file);
        return Task.CompletedTask;
    }
}

public sealed class UbisoftAuthentication(UbisoftApi api, IUbisoftSessionStore store,
    UbisoftSignInCredentialStore? credentials = null, ILogger? log = null) : ILauncherAuthentication
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _twoFactorChallenge;
    private bool _remember;
    private string _pendingEmail = "";
    private UbisoftSignInCredential? _pendingCredential;
    private bool _keepStoredSession;
    private CancellationTokenSource? _renewal;
    private Task? _renewalLoop;

    /// <summary>Extend this long before expiry so a running session never lapses.</summary>
    private static readonly TimeSpan RenewAhead = TimeSpan.FromMinutes(30);

    /// <summary>How often the renewing loop wakes up; the official client extends periodically too.</summary>
    private static readonly TimeSpan RenewInterval = TimeSpan.FromMinutes(10);
    public UbisoftSession? Session { get; private set; }
    // Unknown until the first check: a saved sign-in may still restore the session.
    public AuthenticationStatus AuthenticationStatus { get; private set; } = AuthenticationStatus.Checking;

    /// <summary>The extension of a restored session, which runs after the check so the cached library shows at once.</summary>
    internal Task LaunchExtension { get; private set; } = Task.CompletedTask;
    public event Action<AuthenticationStatus>? StatusChanged;
    // Renewals re-adopt the same account; repeating LoggedIn would make the library restart its refresh.
    private void Publish(AuthenticationStatus status, bool accountChanged = false)
    {
        if (status == AuthenticationStatus && !accountChanged) return;
        AuthenticationStatus = status;
        StatusChanged?.Invoke(status);
    }

    private enum Replay { Reconnected, Rejected, ChallengeRequired, Unreachable }

    /// <returns>True when a two-factor code is required. The password is retained only until the sign-in finishes.</returns>
    public async Task<bool> SignIn(string email, string password, bool remember, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            _twoFactorChallenge = null;
            _pendingEmail = email.Trim();
            _pendingCredential = remember ? new UbisoftSignInCredential(_pendingEmail, password) : null;
            var json = await api.Password(_pendingEmail, password, remember, token);
            if (json.TryGetProperty("twoFactorAuthenticationTicket", out var challenge) && !string.IsNullOrEmpty(challenge.GetString()))
            {
                _twoFactorChallenge = challenge.GetString();
                _remember = remember;
                return true;
            }
            var session = UbisoftSession.Parse(json, remember) with { Email = _pendingEmail };
            await Adopt(session, remember, token);
            // Staying signed in needs the sign-in itself: Ubisoft's ticket lasts hours and its
            // remember-me renewal rejects third-party clients.
            if (remember && _pendingCredential is { } credential) credentials?.Save(credential);
            else credentials?.Delete();
            ClearPendingSignIn();
            log?.Information("Ubisoft: signed in; account remembered={Remembered}", remember);
            return false;
        }
        catch
        {
            ClearPendingSignIn();
            throw;
        }
        finally { _gate.Release(); }
    }
    public async Task CompleteTwoFactor(string code, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_twoFactorChallenge is null) throw new InvalidOperationException("Start sign-in before submitting a code.");
            var json = await api.TwoFactor(_twoFactorChallenge, code, token);
            var email = _pendingEmail;
            await Adopt(UbisoftSession.Parse(json, _remember) with { Email = email }, _remember, token);
            if (_remember && _pendingCredential is { } credential) credentials?.Save(credential);
            else credentials?.Delete();
            ClearPendingSignIn();
            log?.Information("Ubisoft: two-factor sign-in completed; account remembered={Remembered}", _remember);
        }
        catch
        {
            ClearPendingSignIn();
            throw;
        }
        finally { _gate.Release(); }
    }
    public void CancelSignIn()
    {
        _gate.Wait();
        try { ClearPendingSignIn(); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Completes sign-in from the embedded browser login's own session response (the JSON body of its
    /// <c>POST /v3/profiles/sessions</c> call, the same endpoint and shape <see cref="SignIn"/> uses).
    /// There is no typed password to remember here, so a silent reconnect on a later launch relies on
    /// the session's own remember-me ticket; if that has also expired, the browser login reopens.
    /// </summary>
    public async Task SignInWithBrowserSession(JsonElement sessionJson, CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            var session = UbisoftSession.Parse(sessionJson, remember: true);
            await Adopt(session, remember: !string.IsNullOrEmpty(session.RememberMeTicket), token);
            credentials?.Delete();
            ClearPendingSignIn();
            log?.Information("Ubisoft: signed in through the browser login");
        }
        finally { _gate.Release(); }
    }

    private void ClearPendingSignIn()
    {
        _twoFactorChallenge = null;
        _pendingEmail = "";
        _pendingCredential = null;
    }
    public Task<LauncherUser?> GetUser(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var session = Session;
        return Task.FromResult(session is null ? null
            : new LauncherUser(string.IsNullOrWhiteSpace(session.Name) ? null : session.Name,
                string.IsNullOrWhiteSpace(session.UserId) ? null : session.UserId));
    }

    public async Task<AuthenticationStatus> CheckAuthStatus()
    {
        await _gate.WaitAsync();
        try
        {
            // Re-checking a live session stays silent unless its outcome differs.
            if (AuthenticationStatus != AuthenticationStatus.LoggedIn) Publish(AuthenticationStatus.Checking);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var fromStore = Session is null;
            var session = Session ?? await store.Load(timeout.Token);
            if (session is null) return await RestoreRememberedSessionAsync(timeout.Token);
            // A session loaded from disk is the remembered identity; an in-memory non-remembered session stays ephemeral.
            if (fromStore) _keepStoredSession = true;
            var keepStored = _keepStoredSession;
            LastEmail = session.Email;
            log?.Information("Ubisoft: stored session found, expires in {Minutes:0} minutes",
                (session.ExpiresAt - DateTimeOffset.UtcNow).TotalMinutes);
            if (session.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2))
            {
                // Still valid: use it now and extend it in the background, so the library does not wait on Ubisoft.
                Session = session;
                Publish(AuthenticationStatus.LoggedIn);
                StartRenewal();
                LaunchExtension = Task.Run(() => ExtendRestoredSessionAsync(session, keepStored));
                return AuthenticationStatus;
            }
            var usable = await RenewStoredSessionAsync(session, timeout.Token);
            if (usable is null) return AuthenticationStatus;
            await api.Get(usable, "/v3/users/me", timeout.Token);
            await Adopt(usable, keepStored, timeout.Token);
        }
        catch (UbisoftApiException ex) when (ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return await RecoverRefusedTicketAsync(ex);
        }
        catch (Exception) { StopRenewal(); Session = null; Publish(AuthenticationStatus.LoginFailed); }
        finally { _gate.Release(); }
        return AuthenticationStatus;
    }

    private async Task<AuthenticationStatus> RestoreRememberedSessionAsync(CancellationToken token)
    {
        log?.Information("Ubisoft: no stored session; remembered sign-in {Remembered}",
            credentials?.Exists == true ? "available" : "missing");
        // Nothing usable on disk, but a remembered sign-in can still restore the session.
        if (await TrySilentSignInAsync(token) == Replay.Reconnected) return AuthenticationStatus;
        Publish(AuthenticationStatus.LoggedOut);
        return AuthenticationStatus;
    }

    private async Task ExtendRestoredSessionAsync(UbisoftSession session, bool keepStored)
    {
        await _gate.WaitAsync();
        try
        {
            // A logout or a newer sign-in already replaced it.
            if (!ReferenceEquals(Session, session)) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            // Extend now so the next launch finds a live ticket.
            var parsed = UbisoftSession.Parse(await api.Extend(session, keepStored, timeout.Token), keepStored);
            await Adopt(CarryOver(parsed, session, keepStored), keepStored, timeout.Token);
            log?.Information("Ubisoft: session extended at launch");
        }
        catch (UbisoftApiException ex) when (ex.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            await RecoverRefusedTicketAsync(ex);
        }
        catch (Exception ex)
        {
            // Offline or unreachable: keep the restored ticket; the renewal loop extends it later.
            log?.Warning("Ubisoft: launch extension could not reach the service ({ErrorType})", ex.GetType().Name);
        }
        finally { _gate.Release(); }
    }

    private async Task<UbisoftSession?> RenewStoredSessionAsync(UbisoftSession session, CancellationToken token)
    {
        // Renewal is expected to fail: Ubisoft answers 401 "Ticket is invalid" to
        // third-party clients. Fall back to replaying a remembered sign-in when available.
        if (string.IsNullOrEmpty(session.RememberMeTicket))
        {
            await RecoverRefusedTicketAsync("Stored session has no remember-me ticket");
            return null;
        }
        var parsed = UbisoftSession.Parse(await api.Remember(session.RememberMeTicket, token), true);
        return CarryOver(parsed, session, keepRememberMe: true);
    }

    private static UbisoftSession CarryOver(UbisoftSession parsed, UbisoftSession previous, bool keepRememberMe) =>
        parsed with
        {
            Email = previous.Email,
            RememberMeTicket = keepRememberMe && string.IsNullOrEmpty(parsed.RememberMeTicket)
                ? previous.RememberMeTicket : parsed.RememberMeTicket
        };

    internal async Task<AuthenticationStatus> HandleDemuxAuthFailureAsync(UbisoftSession rejectedSession, bool banned)
    {
        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(Session, rejectedSession)) return AuthenticationStatus;
            if (banned)
            {
                StopRenewal();
                Session = null;
                log?.Warning("Ubisoft: Demux reported the account as banned; signed out");
                Publish(AuthenticationStatus.LoggedOut);
                return AuthenticationStatus;
            }
            return await RecoverRefusedTicketAsync("Demux auth rejected");
        }
        finally { _gate.Release(); }
    }

    private Task<AuthenticationStatus> RecoverRefusedTicketAsync(UbisoftApiException error) =>
        RecoverRefusedTicketAsync(error.Status.ToString());

    private async Task<AuthenticationStatus> RecoverRefusedTicketAsync(string reason)
    {
        // The ticket is no longer accepted. Reconnect silently when the person asked to stay
        // signed in; otherwise sign out but keep the stored session so the next sign-in is pre-filled.
        StopRenewal();
        Session = null;
        log?.Information("Ubisoft: stored ticket refused ({Reason}); replaying the remembered sign-in", reason);
        switch (await TrySilentSignInAsync(CancellationToken.None))
        {
            case Replay.Reconnected:
                return AuthenticationStatus;
            case Replay.Rejected:
                log?.Warning("Ubisoft: could not reconnect automatically; signed out");
                Publish(AuthenticationStatus.LoggedOut);
                break;
            default:
                // A pending code or an unreachable service is not a refusal of the account.
                log?.Warning("Ubisoft: could not reconnect automatically; sign-in required");
                Publish(AuthenticationStatus.LoginFailed);
                break;
        }
        return AuthenticationStatus;
    }
    /// <summary>
    /// Reconnects with the stored sign-in, the way the official client does after its ticket dies.
    /// A challenge or rejection is not an error to report: it simply leaves the person to sign in.
    /// </summary>
    private async Task<Replay> TrySilentSignInAsync(CancellationToken token)
    {
        if (credentials?.Load() is not { } stored)
        {
            log?.Information("Ubisoft: no remembered sign-in to replay");
            return Replay.Rejected;
        }
        LastEmail = stored.Email;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var json = await api.Password(stored.Email, stored.Password, true, timeout.Token);
            if (json.TryGetProperty("twoFactorAuthenticationTicket", out var challenge) &&
                !string.IsNullOrEmpty(challenge.GetString()))
            {
                // Silent reconnection cannot answer a code; the dialog completes it.
                _twoFactorChallenge = challenge.GetString();
                _remember = true;
                _pendingEmail = stored.Email;
                _pendingCredential = stored;
                return Replay.ChallengeRequired;
            }
            var session = UbisoftSession.Parse(json, true) with { Email = stored.Email };
            _keepStoredSession = true;
            await Adopt(session, true, timeout.Token);
            ClearPendingSignIn();
            log?.Information("Ubisoft: reconnected with the remembered sign-in");
            return Replay.Reconnected;
        }
        catch (UbisoftApiException error) when (error.Status is HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest
            or HttpStatusCode.Forbidden)
        {
            log?.Warning("Ubisoft: remembered sign-in was refused ({Status})", error.Status);
            return Replay.Rejected;
        }
        catch (Exception error) when (error is UbisoftApiException or System.Net.Http.HttpRequestException
            or OperationCanceledException)
        {
            log?.Warning("Ubisoft: remembered sign-in could not reach the service ({ErrorType})", error.GetType().Name);
            return Replay.Unreachable;
        }
    }

    /// <summary>
    /// Keeps a running session alive by extending it before it expires, the way the official client
    /// does. Nothing is written to disk beyond the refreshed ticket.
    /// </summary>
    private void StartRenewal()
    {
        if (_renewalLoop is { IsCompleted: false }) return;
        _renewal?.Cancel();
        _renewal = new CancellationTokenSource();
        var token = _renewal.Token;
        _renewalLoop = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(RenewInterval, token); }
                catch (OperationCanceledException) { return; }
                try { await ExtendIfNeededAsync(token); }
                catch (OperationCanceledException) { return; }
                catch (Exception) { /* The next tick retries; the stored session is untouched. */ }
            }
        }, token);
    }

    private void StopRenewal()
    {
        _renewal?.Cancel();
        _renewal = null;
        _renewalLoop = null;
    }

    /// <summary>Extends the session when it is close to expiry; a no-op while it has time left.</summary>
    public async Task ExtendIfNeededAsync(CancellationToken token = default)
    {
        await _gate.WaitAsync(token);
        try
        {
            var session = Session;
            if (session is null || session.ExpiresAt - DateTimeOffset.UtcNow > RenewAhead) return;
            if (session.ExpiresAt <= DateTimeOffset.UtcNow) return; // Too late: only a new sign-in helps.
            var parsed = UbisoftSession.Parse(await api.Extend(session, _keepStoredSession, token), _keepStoredSession);
            await Adopt(CarryOver(parsed, session, _keepStoredSession), _keepStoredSession, token);
            log?.Information("Ubisoft: renewal extended the session");
        }
        catch (UbisoftApiException error)
        {
            // Keep the current ticket; the loop tries again before it lapses.
            log?.Warning("Ubisoft: renewal refused ({Status}); keeping the current ticket", error.Status);
        }
        catch (Exception error)
        {
            log?.Warning("Ubisoft: renewal could not reach the service ({ErrorType})", error.GetType().Name);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Address of the last remembered account, for prefilling the sign-in dialog.</summary>
    public string LastEmail { get; private set; } = "";

    public async Task<UbisoftSession> RequireSession(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var current = Session;
        if (current is null || current.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2)) await CheckAuthStatus();
        token.ThrowIfCancellationRequested();
        return Session ?? throw new InvalidOperationException("Connect your Ubisoft account again.");
    }
    private async Task Adopt(UbisoftSession session, bool remember, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (remember) await store.Save(session, token);
        else await store.Delete();
        _keepStoredSession = remember;
        LastEmail = session.Email;
        var accountChanged = Session?.UserId != session.UserId;
        Session = session;
        Publish(AuthenticationStatus.LoggedIn, accountChanged);
        StartRenewal();
    }
    public async Task Logout()
    {
        await _gate.WaitAsync();
        try
        {
            StopRenewal();
            _keepStoredSession = false;
            LastEmail = "";
            ClearPendingSignIn();
            credentials?.Delete();
            await Clear();
            log?.Information("Ubisoft: disconnected and forgot the stored session");
        }
        finally { _gate.Release(); }
    }
    private async Task Clear()
    {
        await store.Delete();
        Session = null;
        ClearPendingSignIn();
        Publish(AuthenticationStatus.LoggedOut);
    }
}
