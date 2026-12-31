using System.Net.Http.Headers;
using System.Net;
using System.Runtime.CompilerServices;
using Crimson.Core;
using Crimson.Utils;
using Serilog.Core;
using Serilog.Events;
using Serilog;

namespace Crimson.Tests;

public sealed class SecurityContainmentTests
{
    [Theory]
    [InlineData("http://download.epicgames.com/file.chunk")]
    [InlineData("https://download.epicgames.com.evil.test/file.chunk")]
    [InlineData("https://user@download.epicgames.com/file.chunk")]
    [InlineData("https://download.epicgames.com:444/file.chunk")]
    public void ContentPolicy_RejectsUnapprovedUris(string value)
    {
        Assert.Throws<InvalidOperationException>(() => EpicEndpointPolicy.RequireContentUri(value));
    }

    [Fact]
    public void ContentPolicy_TryGetAcceptsApprovedEpicCdnUri()
    {
        Assert.True(EpicEndpointPolicy.TryGetContentUri(
            "https://cdn1.epicgames.com/spt-assets/example/image.jpg",
            out var uri));
        Assert.Equal("cdn1.epicgames.com", uri.Host);
    }

    [Theory]
    [InlineData("https://eos-cloudsaves-live.s3.amazonaws.com/savesync/account/game/manifests/x.manifest?sig=1")]
    [InlineData("https://datastorage-public-service-liveegs.live.use1a.on.epicgames.com/api/v1/data/egstore/x")]
    public void CloudSaveFilePolicy_AcceptsPreSignedSaveHosts(string value)
    {
        Assert.Equal(new Uri(value).AbsoluteUri, EpicEndpointPolicy.RequireCloudSaveFileUri(value).AbsoluteUri);
    }

    [Theory]
    [InlineData("http://eos-cloudsaves-live.s3.amazonaws.com/savesync/x")]
    [InlineData("https://evil.s3.amazonaws.com/savesync/x")]
    [InlineData("https://eos-cloudsaves-live.s3.amazonaws.com.evil.test/x")]
    [InlineData("https://user@eos-cloudsaves-live.s3.amazonaws.com/x")]
    [InlineData("https://cdn1.epicgames.com/spt-assets/example/image.jpg")]
    public void CloudSaveFilePolicy_RejectsUnapprovedUris(string value)
    {
        Assert.Throws<InvalidOperationException>(() => EpicEndpointPolicy.RequireCloudSaveFileUri(value));
    }

    [Theory]
    [InlineData("not a URI")]
    [InlineData("file:///C:/games/image.jpg")]
    [InlineData("http://cdn1.epicgames.com/image.jpg")]
    [InlineData("https://localhost/image.jpg")]
    [InlineData("https://user@cdn1.epicgames.com/image.jpg")]
    public void ContentPolicy_TryGetRejectsUnsafeImageUris(string value)
    {
        Assert.False(EpicEndpointPolicy.TryGetContentUri(value, out _));
    }

    [Theory]
    [InlineData("http://store.epicgames.com/graphql")]
    [InlineData("https://store.epicgames.com.evil.test/graphql")]
    [InlineData("https://user@store.epicgames.com/graphql")]
    [InlineData("https://store.epicgames.com:444/graphql")]
    public void StorePolicy_RejectsUnapprovedUris(string value)
    {
        Assert.Throws<InvalidOperationException>(() => EpicEndpointPolicy.RequireStoreUri(value));
    }

    [Fact]
    public void ApiPolicy_AllowsOwnershipTokenHost()
    {
        var uri = EpicEndpointPolicy.RequireApiUri(
            "https://ecommerceintegration-public-service-ecomprod02.ol.epicgames.com/ownershipToken");

        Assert.Equal("ecommerceintegration-public-service-ecomprod02.ol.epicgames.com", uri.Host);
    }

    [Theory]
    [InlineData("http://ecommerceintegration-public-service-ecomprod02.ol.epicgames.com/ownershipToken")]
    [InlineData("https://ecommerceintegration-public-service-ecomprod02.ol.epicgames.com.evil.test/ownershipToken")]
    public void ApiPolicy_RejectsUnapprovedOwnershipUris(string value)
    {
        Assert.Throws<InvalidOperationException>(() => EpicEndpointPolicy.RequireApiUri(value));
    }

    [Fact]
    public void ApiPolicy_AllowsLibraryServiceHost()
    {
        var uri = EpicEndpointPolicy.RequireApiUri("https://library-service.live.use1a.on.epicgames.com/library/api/public/playtime");
        Assert.Equal("library-service.live.use1a.on.epicgames.com", uri.Host);
    }

    [Theory]
    [InlineData("http://library-service.live.use1a.on.epicgames.com/library")]
    [InlineData("https://library-service.live.use1a.on.epicgames.com.evil.test/library")]
    [InlineData("https://user@library-service.live.use1a.on.epicgames.com/library")]
    [InlineData("https://library-service.live.use1a.on.epicgames.com:444/library")]
    public void ApiPolicy_RejectsUnapprovedLibraryUris(string value)
    {
        Assert.Throws<InvalidOperationException>(() => EpicEndpointPolicy.RequireApiUri(value));
    }

    [Fact]
    public void StorePolicy_AllowsLauncherGraphQlHost()
    {
        var uri = EpicEndpointPolicy.RequireStoreUri("https://launcher.store.epicgames.com/graphql");

        Assert.Equal("launcher.store.epicgames.com", uri.Host);
    }

    [Fact]
    public void LoginMessageGate_ValidatesOriginSchemaBoundsAndReplay()
    {
        var gate = new EpicLoginMessageGate();
        const string valid = "{\"type\":\"set_exchange_code\",\"code\":\"Code_123-abc\"}";

        Assert.True(gate.TryAccept("https://www.epicgames.com/id/login", valid, out var code));
        Assert.Equal("Code_123-abc", code);
        Assert.False(gate.TryAccept("https://www.epicgames.com/id/login", valid, out _));
        Assert.False(gate.TryAccept("https://www.epicgames.com.evil.test/id/login", valid, out _));
        Assert.False(gate.TryAccept(
            "https://www.epicgames.com/id/login",
            "{\"type\":\"unexpected\",\"code\":\"Code_456\"}",
            out _));
        Assert.False(gate.TryAccept(
            "https://www.epicgames.com/id/login",
            "{\"type\":\"set_exchange_code\",\"code\":\"Code_456\",\"extra\":true}",
            out _));
        Assert.False(gate.TryAccept(
            "https://www.epicgames.com/id/login",
            new string('x', EpicLoginMessageGate.MaximumMessageLength + 1),
            out _));
    }

    [Fact]
    public void Redactor_RemovesSignedQueriesAndSensitiveFields()
    {
        const string secret = "CANARY_SECRET_4f29";
        var uri = $"https://download.epicgames.com/chunk?token={secret}&signature={secret}";
        var fields = $"access_token={secret} refresh_token:{secret} password=\"{secret}\"";

        var redactedUri = SensitiveDataRedactor.UriWithoutQuery(uri);
        var redactedFields = SensitiveDataRedactor.Fields(fields);

        Assert.Equal("https://download.epicgames.com/chunk", redactedUri);
        Assert.DoesNotContain(secret, redactedUri, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, redactedFields, StringComparison.Ordinal);
        Assert.Contains(SensitiveDataRedactor.Redacted, redactedFields, StringComparison.Ordinal);
    }

    [Fact]
    public void Redactor_HandlesMultiTokenAuthorizationQuotedSpacesAndUbisoftSecrets()
    {
        var input = string.Join(" ",
            "Authorization: Bearer SECRET_BEARER_1",
            "Authorization: Basic SECRET_BASIC_2",
            "Authorization: Ubi_v1 t=SECRET_UBI_3",
            "\"password\": \"correct horse battery\"",
            "\"ticket\": \"SECRET_TICKET_4\"",
            "\"rememberMeTicket\": \"SECRET_REMEMBER_5\"",
            "\"twoFactorAuthenticationTicket\": \"SECRET_2FA_6\"",
            "Ubi-SessionId: SECRET_SESSION_7",
            "Ubi-2FA-Code: 987654");

        var redacted = SensitiveDataRedactor.Fields(input);

        Assert.DoesNotContain("SECRET_BEARER_1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_BASIC_2", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_UBI_3", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("correct", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("horse", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("battery", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_TICKET_4", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_REMEMBER_5", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_2FA_6", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_SESSION_7", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("987654", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Redactor_RemovesEaOAuthSecrets()
    {
        var input = string.Join("&",
            "client_id=JUNO_PC_CLIENT",
            "client_secret=SECRET_CLIENT_1",
            "code_verifier=SECRET_VERIFIER_2",
            "pc_sign=SECRET_PAYLOAD.SECRET_SIGNATURE_3",
            "requestToken=SECRET_TICKET_6",
            "grant_type=authorization_code") +
            " {\"id_token\":\"SECRET_ID_4\",\"clientSecret\":\"SECRET_CLIENT_5\",\"licenseKey\":\"SECRET_KEY_7\"}";

        var redacted = SensitiveDataRedactor.Fields(input);

        foreach (var secret in new[] { "SECRET_CLIENT_1", "SECRET_VERIFIER_2", "SECRET_PAYLOAD", "SECRET_SIGNATURE_3", "SECRET_ID_4", "SECRET_CLIENT_5", "SECRET_TICKET_6", "SECRET_KEY_7" })
            Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("client_id=JUNO_PC_CLIENT", redacted, StringComparison.Ordinal);
        Assert.Contains("grant_type=authorization_code", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OAuthFailure_DoesNotMutateDefaultAuthorizationOrLogSecrets()
    {
        const string exchangeCanary = "ExchangeCanary_4f29";
        const string responseCanary = "ResponseCanary_9a11";
        AuthenticationHeaderValue? authorization = null;
        string? body = null;
        using var client = new HttpClient(new StubHttpMessageHandler(async request =>
        {
            authorization = request.Headers.Authorization;
            body = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent($"{{\"access_token\":\"{responseCanary}\"}}")
            };
        }));
        var sink = new CapturingSink();
        using var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var storage = (Storage)RuntimeHelpers.GetUninitializedObject(typeof(Storage));
        var manager = new EpicAuthManager(
            logger,
            storage,
            new TestCredentialProtector(),
            client);

        await manager.DoExchangeLogin(exchangeCanary);

        Assert.Equal("Basic", authorization?.Scheme);
        Assert.Contains(exchangeCanary, body, StringComparison.Ordinal);
        Assert.Null(client.DefaultRequestHeaders.Authorization);
        Assert.DoesNotContain(exchangeCanary, sink.Messages, StringComparison.Ordinal);
        Assert.DoesNotContain(responseCanary, sink.Messages, StringComparison.Ordinal);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => send(request);
    }

    private sealed class CapturingSink : ILogEventSink
    {
        private readonly List<string> _messages = [];

        public string Messages => string.Join(Environment.NewLine, _messages);

        public void Emit(LogEvent logEvent) => _messages.Add(logEvent.RenderMessage());
    }
}
