using System.Net;
using System.Text.Json;
using Crimson.Providers;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaAuthenticationTests
{
    [Fact]
    public void Pkce_and_machine_signature_match_independent_vectors()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            EaOAuth.CreatePkce("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk").Challenge);
        var signed = EaPcSign.Build(new EaMachineFields("123456789", "synthetic-disk", "$001122334455", 4660),
            "2026-1-5 9:3:7:42", 2, Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        Assert.Equal("eyJhdiI6InYxIiwiYnNuIjpudWxsLCJnaWQiOjQ2NjAsImhzbiI6InN5bnRoZXRpYy1kaXNrIiwibWFjIjoiJDAwMTEyMjMzNDQ1NSIsIm1pZCI6IjEyMzQ1Njc4OSIsIm1zbiI6bnVsbCwic3YiOiJ2MiIsInRzIjoiMjAyNi0xLTUgOTozOjc6NDIifQ.XH2rgm3Ee94ED5nWPnDxd48vxX2e122iEViIKhmrEfg", signed);
        Assert.Equal("2457244278", EaLaunch.RunToPlayCode(new DateOnly(2026, 12, 12)));
    }

    [Theory]
    [InlineData("https://example.com/html/login_successful.html?code=test")]
    [InlineData("qrc://example.com/html/login_successful.html?code=test")]
    [InlineData("qrc:///html/login_successful.html?code=a&code=b")]
    [InlineData("qrc:///html/login_successful.html?code=")]
    public void Redirects_must_match_and_have_one_nonempty_code(string uri) =>
        Assert.Throws<EaAuthException>(() => EaOAuth.ParseRedirect(uri));

    [Theory]
    [InlineData("3600")]
    [InlineData("\"3600\"")]
    public void Refresh_keeps_omitted_credentials_and_accepts_numeric_or_string_expiry(string expiry)
    {
        using var json = JsonDocument.Parse("{\"access_token\":\"new\",\"expires_in\":" + expiry + "}");
        var previous = EaTestContext.Session().Tokens with { IdToken = "synthetic-id" };
        var now = DateTimeOffset.UtcNow;
        var result = EaTokenSet.FromResponse(json.RootElement, now, previous);
        Assert.Equal(now.AddHours(1), result.ExpiresAt);
        Assert.Equal(previous.RefreshToken, result.RefreshToken);
        Assert.Equal(previous.IdToken, result.IdToken);
    }

    [Fact]
    public async Task Sign_in_checks_state_and_persists_only_protected_tokens()
    {
        await using var context = new EaTestContext();
        Assert.False(Directory.Exists(context.ProviderRoot));
        var attempt = await context.Auth.BeginSignInAsync();
        Assert.False(Directory.Exists(context.ProviderRoot));
        await Assert.ThrowsAsync<EaAuthException>(() => context.Auth.CompleteSignInAsync(attempt, EaOAuth.RedirectUri + "?code=synthetic&state=wrong"));
        Assert.Equal(0, context.TokenRequests);
        await context.Auth.CompleteSignInAsync(attempt, EaOAuth.RedirectUri + "?code=synthetic&state=" + attempt.State);
        Assert.Equal(AuthenticationStatus.LoggedIn, context.Auth.AuthenticationStatus);
        Assert.Equal("test-user", (await context.Auth.GetUser())!.AccountId);
        Assert.DoesNotContain("renewed-access", await File.ReadAllTextAsync(Path.Combine(context.ProviderRoot, "session.dat")));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    public async Task Only_rejected_refresh_credentials_are_removed(HttpStatusCode status, bool rejected)
    {
        await using var context = new EaTestContext();
        await context.Sessions.SaveAsync(EaTestContext.Session() with
        {
            Tokens = EaTestContext.Session().Tokens with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }
        }, CancellationToken.None);
        context.ApiResponse = (_, _) => Task.FromResult(EaTestContext.Json(new { error = "invalid_grant" }, status));
        Assert.Equal(rejected ? AuthenticationStatus.LoggedOut : AuthenticationStatus.LoginFailed, await context.Auth.CheckAuthStatus());
        Assert.Equal(rejected, await context.Sessions.LoadAsync(CancellationToken.None) is null);
    }

    [Fact]
    public async Task An_error_page_instead_of_a_token_reply_keeps_the_session()
    {
        await using var context = new EaTestContext();
        await context.Sessions.SaveAsync(EaTestContext.Session() with
        {
            Tokens = EaTestContext.Session().Tokens with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }
        }, CancellationToken.None);
        context.ApiResponse = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("<html>") });
        var error = await Assert.ThrowsAsync<EaApiException>(() => context.Api.ExchangeTokenAsync([], null, CancellationToken.None));
        Assert.False(error.RequiresSignIn);
        Assert.Equal(AuthenticationStatus.LoginFailed, await context.Auth.CheckAuthStatus());
        Assert.NotNull(await context.Sessions.LoadAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Switching_accounts_while_signed_in_is_announced_and_ends_the_old_accounts_work(bool signIn)
    {
        await using var context = new EaTestContext();
        await context.Connect(EaTestContext.Session("old-user"));
        var generation = context.Auth.Generation;
        var announced = new List<AuthenticationStatus>();
        context.Auth.StatusChanged += announced.Add;
        if (signIn)
        {
            var attempt = await context.Auth.BeginSignInAsync();
            await context.Auth.CompleteSignInAsync(attempt, EaOAuth.RedirectUri + "?code=synthetic&state=" + attempt.State);
        }
        else await context.Connect();
        Assert.Equal("test-user", context.Auth.Session!.Identity.UserId);
        Assert.Equal([AuthenticationStatus.LoggedIn], announced);
        Assert.NotEqual(generation, context.Auth.Generation);

        // Checking the same account again stays silent.
        await context.Auth.CheckAuthStatus();
        Assert.Single(announced);
    }

    [Fact]
    public async Task Logout_cannot_be_undone_by_an_inflight_sign_in()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.ApiResponse = async (request, ct) =>
        {
            if (request.RequestUri!.AbsoluteUri == EaOAuth.TokenEndpoint)
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                return EaTestContext.Json(new { access_token = "late-access", expires_in = 3600 });
            }
            return EaTestContext.Json(new { data = new { me = new { userId = "late-user" } } });
        };
        var attempt = await context.Auth.BeginSignInAsync();
        var completion = context.Auth.CompleteSignInAsync(attempt, EaOAuth.RedirectUri + "?code=synthetic&state=" + attempt.State);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var logout = context.Auth.Logout();
        release.SetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => completion);
        await logout;
        Assert.Null(await context.Sessions.LoadAsync(CancellationToken.None));
        Assert.Null(context.Auth.Session);
    }

    [Fact]
    public async Task Separate_auth_instances_serialize_refresh_and_reuse_the_rotated_token()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var second = new EaAuthentication(context.Api, new EaSessionStore(context.ProviderRoot, context.Protector),
            context.Client, new EaTestContext.Machine());
        await second.CheckAuthStatus();
        await context.Sessions.SaveAsync(EaTestContext.Session() with
        {
            Tokens = EaTestContext.Session().Tokens with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }
        }, CancellationToken.None);
        var results = await Task.WhenAll(context.Auth.RequireSessionAsync(), second.RequireSessionAsync());
        Assert.Equal(1, context.TokenRequests);
        Assert.All(results, result => Assert.Equal("renewed-access", result.Tokens.AccessToken));
    }

    [Fact]
    public async Task Refresh_uses_the_supplied_application_client()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await context.Sessions.SaveAsync(EaTestContext.Session() with
        {
            Tokens = EaTestContext.Session().Tokens with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }
        }, CancellationToken.None);
        context.ApiResponse = async (request, ct) =>
        {
            var fields = (await request.Content!.ReadAsStringAsync(ct)).Split('&')
                .Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
            Assert.Equal("refresh_token", fields["grant_type"]);
            Assert.Equal(context.Client.ClientSecret, fields["client_secret"]);
            return EaTestContext.Json(new { access_token = "refreshed", expires_in = 3600 });
        };

        Assert.Equal("refreshed", (await context.Auth.RequireSessionAsync()).Tokens.AccessToken);
    }

    [Fact]
    public async Task A_caller_that_gives_up_does_not_lose_the_replaced_refresh_token()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        using var caller = new CancellationTokenSource();
        var auth = new EaAuthentication(context.Api, new CancellingStore(context.Sessions, caller), context.Client, new EaTestContext.Machine());
        await auth.CheckAuthStatus();
        await context.Sessions.SaveAsync(EaTestContext.Session() with
        {
            Tokens = EaTestContext.Session().Tokens with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }
        }, CancellationToken.None);
        context.ApiResponse = (_, _) => Task.FromResult(EaTestContext.Json(new { access_token = "new-access", refresh_token = "replaced", expires_in = 3600 }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => auth.RequireSessionAsync(caller.Token));
        Assert.Equal("replaced", (await context.Sessions.LoadAsync(CancellationToken.None))!.Tokens.RefreshToken);
    }

    /// <summary>The caller cancels at the last moment, just as the renewed session is saved.</summary>
    private sealed class CancellingStore(IEaSessionStore store, CancellationTokenSource caller) : IEaSessionStore
    {
        public Task<EaSession?> LoadAsync(CancellationToken ct) => store.LoadAsync(ct);
        public Task SaveAsync(EaSession session, CancellationToken ct)
        {
            caller.Cancel();
            return store.SaveAsync(session, ct);
        }
        public Task DeleteAsync() => store.DeleteAsync();
    }

    [Fact]
    public async Task A_removed_session_does_not_leave_the_previous_user_visible()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        await context.Sessions.DeleteAsync();
        Assert.Equal(AuthenticationStatus.LoggedOut, await context.Auth.CheckAuthStatus());
        Assert.Null(await context.Auth.GetUser());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_vanished_or_unreadable_session_signs_the_account_out_on_use(bool unreadable)
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var generation = context.Auth.Generation;
        var statuses = new List<AuthenticationStatus>();
        context.Auth.StatusChanged += statuses.Add;
        if (unreadable) await File.WriteAllTextAsync(Path.Combine(context.ProviderRoot, "session.dat"), "corrupt");
        else await context.Sessions.DeleteAsync();

        await Assert.ThrowsAsync<EaAuthException>(() => context.Auth.RequireSessionAsync());

        Assert.Null(context.Auth.Session);
        Assert.NotEqual(generation, context.Auth.Generation);
        Assert.Equal(AuthenticationStatus.LoggedOut, context.Auth.AuthenticationStatus);
        Assert.Equal([AuthenticationStatus.LoggedOut], statuses);
    }

    [Fact]
    public async Task A_check_superseded_by_logout_is_not_reported_as_a_failure()
    {
        await using var context = new EaTestContext();
        var (check, release) = await StartBlockedCheck(context);
        var statuses = new List<AuthenticationStatus>();
        context.Auth.StatusChanged += statuses.Add;
        var logout = context.Auth.Logout();
        release.SetResult();
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        await logout.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([AuthenticationStatus.LoggedOut], statuses);
    }

    [Fact]
    public async Task Opening_sign_in_does_not_supersede_a_running_check()
    {
        await using var context = new EaTestContext();
        var (check, release) = await StartBlockedCheck(context);
        await context.Auth.BeginSignInAsync();
        release.SetResult();
        Assert.Equal(AuthenticationStatus.LoggedIn, await check.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("refreshed-access", context.Auth.Session!.Tokens.AccessToken);
    }

    // Starts a check whose token refresh waits until the returned source is completed.
    private static async Task<(Task<AuthenticationStatus> Check, TaskCompletionSource Release)> StartBlockedCheck(EaTestContext context)
    {
        await context.Sessions.SaveAsync(EaTestContext.Session() with
        {
            Tokens = EaTestContext.Session().Tokens with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }
        }, CancellationToken.None);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.ApiResponse = async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return EaTestContext.Json(new { access_token = "refreshed-access", expires_in = 3600 });
        };
        var check = context.Auth.CheckAuthStatus();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        return (check, release);
    }
}
