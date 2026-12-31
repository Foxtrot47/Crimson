using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;

namespace Crimson.Providers.Ea;

public interface IEaSessionStore
{
    ValueTask<IAsyncDisposable?> AcquireLockAsync(CancellationToken ct) => ValueTask.FromResult<IAsyncDisposable?>(null);
    Task<EaSession?> LoadAsync(CancellationToken ct);
    Task SaveAsync(EaSession session, CancellationToken ct);
    Task DeleteAsync();
}

public sealed class EaSessionStore(string providerRoot, ICredentialProtector protector) : IEaSessionStore
{
    private readonly string _file = Path.Combine(providerRoot, "session.dat");
    public async ValueTask<IAsyncDisposable?> AcquireLockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(providerRoot);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new FileStream(_file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (IsHeldElsewhere(error)) { await Task.Delay(50, ct); }
        }
    }
    /// <summary>Any other failure, such as a missing drive, would never end and must not be waited out.</summary>
    private static bool IsHeldElsewhere(IOException error) =>
        !OperatingSystem.IsWindows() || (error.HResult & 0xFFFF) is 32 or 33; // sharing or lock violation
    public async Task<EaSession?> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_file)) return null;
        try
        {
            return JsonSerializer.Deserialize(protector.Unprotect(await File.ReadAllTextAsync(_file, ct)), EaJsonContext.Default.EaSession);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException
            or JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }
    public Task SaveAsync(EaSession session, CancellationToken ct) =>
        EaFile.WriteAtomicAsync(_file, protector.Protect(JsonSerializer.Serialize(session, EaJsonContext.Default.EaSession)), ct);
    public Task DeleteAsync()
    {
        if (File.Exists(_file)) File.Delete(_file);
        return Task.CompletedTask;
    }
}

public sealed class EaSignInRequest
{
    public required Uri Uri { get; init; }
    internal string Verifier { get; init; } = "";
    internal string State { get; init; } = "";
    internal int Attempt { get; init; }
}

public sealed class EaAuthentication(EaApi api, IEaSessionStore store, EaClientSecrets client, IEaMachineProbe machine,
    Serilog.ILogger? log = null) : ILauncherAuthentication
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _generation;
    // Sign-in attempts have their own counter: opening sign-in must not supersede the current account's work.
    // A newer attempt or a logout supersedes an attempt.
    private int _attempts;
    public EaSession? Session { get; private set; }
    public int Generation => Volatile.Read(ref _generation);
    public AuthenticationStatus AuthenticationStatus { get; private set; } = AuthenticationStatus.Checking;
    public event Action<AuthenticationStatus>? StatusChanged;

    public async Task<EaSignInRequest> BeginSignInAsync(CancellationToken ct = default)
    {
        var attempt = Interlocked.Increment(ref _attempts);
        var fields = EaPcSign.DeriveFields(await machine.CollectAsync(ct));
        var pkce = EaOAuth.CreatePkce();
        var state = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        return new EaSignInRequest
        {
            Uri = EaOAuth.BuildAuthorizationUri(EaPcSign.Build(fields, client, DateTime.Now), pkce.Challenge, state),
            Verifier = pkce.Verifier,
            State = state,
            Attempt = attempt
        };
    }

    public async Task CompleteSignInAsync(EaSignInRequest attempt, string redirectUri, CancellationToken ct = default)
    {
        var redirect = EaOAuth.ParseRedirect(redirectUri);
        if (!redirect.Succeeded || redirect.State != attempt.State)
            throw new EaAuthException("EA sign-in was not completed or its state did not match.");
        await _gate.WaitAsync(ct);
        try
        {
            await using var lease = await store.AcquireLockAsync(ct);
            RequireCurrent(attempt, ct);
            var previous = await store.LoadAsync(ct);
            var tokens = await api.ExchangeTokenAsync(EaOAuth.CodeTokenForm(redirect.Code!, attempt.Verifier, client.ClientSecret), null, ct);
            var identity = await api.GetIdentityAsync(tokens.AccessToken, ct);
            RequireCurrent(attempt, ct);
            var session = new EaSession(tokens, identity);
            await store.SaveAsync(session, ct);
            try { RequireCurrent(attempt, ct); }
            catch
            {
                if (previous is null) await store.DeleteAsync();
                else await store.SaveAsync(previous, CancellationToken.None);
                throw;
            }
            Adopt(session);
        }
        finally { _gate.Release(); }
    }

    public async Task<AuthenticationStatus> CheckAuthStatus()
    {
        await _gate.WaitAsync();
        var generation = Generation;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var lease = await store.AcquireLockAsync(timeout.Token);
            var session = await store.LoadAsync(timeout.Token);
            if (session is null) { Session = null; Publish(AuthenticationStatus.LoggedOut); return AuthenticationStatus; }
            var renewed = await RefreshAsync(session, timeout.Token);
            RequireCurrent(generation, timeout.Token);
            Adopt(renewed);
        }
        catch (EaApiException error) when (error.RequiresSignIn)
        {
            log?.Warning("EA: the stored sign-in was rejected; signed out");
            Session = null;
            Publish(AuthenticationStatus.LoggedOut);
        }
        catch (OperationCanceledException) when (generation != Generation)
        {
            // A logout or account switch superseded this check; it publishes its own outcome.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log?.Warning("EA: the stored sign-in could not be checked ({ErrorType})", error.GetType().Name);
            Session = null;
            Publish(AuthenticationStatus.LoginFailed);
        }
        finally { _gate.Release(); }
        return AuthenticationStatus;
    }

    public async Task<EaSession> RequireSessionAsync(CancellationToken ct = default)
    {
        var generation = Generation;
        await _gate.WaitAsync(ct);
        try
        {
            await using var lease = await store.AcquireLockAsync(ct);
            RequireCurrent(generation, ct);
            var session = Session ?? throw new EaAuthException("Connect an EA account first.");
            var stored = await store.LoadAsync(ct);
            if (stored is null || stored.Identity.UserId != session.Identity.UserId)
            {
                // Another process removed or replaced the session (or it became unreadable): the account is gone.
                log?.Warning("EA: the stored sign-in is missing or belongs to another account; signed out");
                Session = null;
                Interlocked.Increment(ref _generation);
                Publish(AuthenticationStatus.LoggedOut);
                throw new EaAuthException("The stored EA account changed.");
            }
            var renewed = await RefreshAsync(stored, ct);
            RequireCurrent(generation, ct);
            return Session = renewed;
        }
        catch (EaApiException error) when (error.RequiresSignIn)
        {
            log?.Warning("EA: the sign-in could not be renewed; signed out");
            Session = null;
            Interlocked.Increment(ref _generation);
            Publish(AuthenticationStatus.LoggedOut);
            throw;
        }
        finally { _gate.Release(); }
    }

    private async Task<EaSession> RefreshAsync(EaSession session, CancellationToken ct)
    {
        if (session.Tokens.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return session;
        try
        {
            if (string.IsNullOrEmpty(session.Tokens.RefreshToken))
                throw new EaApiException(System.Net.HttpStatusCode.Unauthorized, requiresSignIn: true);
            var tokens = await api.ExchangeTokenAsync(EaOAuth.RefreshTokenForm(session.Tokens.RefreshToken, client.ClientSecret), session.Tokens, ct);
            var renewed = session with { Tokens = tokens };
            // EA may have replaced the refresh token, so a caller that gives up now must not lose the new one.
            await store.SaveAsync(renewed, CancellationToken.None);
            return renewed;
        }
        catch (EaApiException error) when (error.RequiresSignIn)
        {
            // The cross-process lease is still held: never delete a newer account's session.
            await store.DeleteAsync();
            throw;
        }
    }

    public Task<LauncherUser?> GetUser(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Session is { } session
            ? new LauncherUser(session.Identity.DisplayName, session.Identity.UserId) : null);
    }

    public async Task Logout()
    {
        Interlocked.Increment(ref _generation);
        Interlocked.Increment(ref _attempts);
        await _gate.WaitAsync();
        try
        {
            await using var lease = await store.AcquireLockAsync(CancellationToken.None);
            Session = null;
            await store.DeleteAsync();
            Publish(AuthenticationStatus.LoggedOut);
        }
        finally { _gate.Release(); }
    }

    private void RequireCurrent(int generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (generation != Generation) throw new OperationCanceledException("The EA account changed.");
    }
    private void RequireCurrent(EaSignInRequest attempt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (attempt.Attempt != Volatile.Read(ref _attempts)) throw new OperationCanceledException("The EA sign-in was superseded.");
    }
    private void Adopt(EaSession session)
    {
        // Work started for another account must not complete under this one.
        var accountChanged = Session is { } previous && previous.Identity.UserId != session.Identity.UserId;
        if (accountChanged) Interlocked.Increment(ref _generation);
        Session = session;
        Publish(AuthenticationStatus.LoggedIn, accountChanged);
    }
    private void Publish(AuthenticationStatus status, bool accountChanged = false)
    {
        if (status == AuthenticationStatus && !accountChanged) return;
        AuthenticationStatus = status;
        StatusChanged?.Invoke(status);
    }
}

internal static class EaFile
{
    public static Task WriteAtomicAsync(string file, string content, CancellationToken ct) => WriteAtomicAsync(file, Encoding.UTF8.GetBytes(content), ct);
    public static async Task WriteAtomicAsync(string file, byte[] content, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, content, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, file, overwrite: true);
        }
        finally { TryDelete(temporary); }
    }
    /// <summary>For cleanup that must not replace the error that led to it.</summary>
    public static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
