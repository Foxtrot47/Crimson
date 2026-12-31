using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Crimson.Providers.Ea;

public sealed class EaAuthException(string message) : Exception(message);

/// <summary>An OAuth token set. Never logged; persisted only through the protected session store.</summary>
public sealed record EaTokenSet
{
    public override string ToString() => "EA token set";
    [JsonPropertyName("access_token")] public required string AccessToken { get; init; }
    [JsonPropertyName("refresh_token")] public string? RefreshToken { get; init; }
    [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; init; }
    [JsonPropertyName("id_token")] public string? IdToken { get; init; }

    /// <summary>Merges a token response; refresh responses may omit the refresh and ID tokens.</summary>
    public static EaTokenSet FromResponse(JsonElement document, DateTimeOffset now, EaTokenSet? previous = null)
    {
        static string? Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrEmpty(value.GetString()) ? value.GetString() : null;

        var access = Text(document, "access_token") ?? throw new EaAuthException("EA's token response has no access token.");
        var expiresIn = ExpirySeconds(document);
        if (expiresIn is <= 0 or > 365 * 24 * 60 * 60)
            throw new EaAuthException("EA's token response has an invalid expiry.");
        return new EaTokenSet
        {
            AccessToken = access,
            RefreshToken = Text(document, "refresh_token") ?? previous?.RefreshToken,
            ExpiresAt = now.AddSeconds(expiresIn),
            IdToken = Text(document, "id_token") ?? previous?.IdToken,
        };
    }

    private static long ExpirySeconds(JsonElement document)
    {
        if (!document.TryGetProperty("expires_in", out var expires)) return 0;
        return expires.ValueKind switch
        {
            JsonValueKind.Number when expires.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(expires.GetString(), out var text) => text,
            _ => 0
        };
    }
}

/// <summary>
/// The EA desktop client's interactive OAuth flow: an authorization-code request with PKCE (S256) and a
/// <c>pc_sign</c>, completed by intercepting the client's registered <c>qrc:</c> redirect in the embedded browser,
/// and a code exchange authenticated with the embedded client secret.
/// </summary>
public static class EaOAuth
{
    public const string AuthBase = "https://accounts.ea.com";
    public const string TokenEndpoint = AuthBase + "/connect/token";
    public const string ClientId = "JUNO_PC_CLIENT";
    public const string RedirectUri = "qrc:///html/login_successful.html";
    private const string Display = "junoClient/login";
    private const string PkceAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";

    public sealed record Pkce(string Verifier, string Challenge)
    {
        public override string ToString() => "EA PKCE pair";
    }

    public sealed record Redirect(string? Code, string? Error, string? ErrorCode, string? State)
    {
        public bool Succeeded => Code is not null && Error is null;
        public override string ToString() => Succeeded ? "EA authorization redirect" : "EA authorization redirect (failed)";
    }

    public static Pkce CreatePkce(string? verifier = null)
    {
        verifier ??= RandomNumberGenerator.GetString(PkceAlphabet, 64);
        return new Pkce(verifier, EaPcSign.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    /// <summary>The decimal 31-bit nonce shape the desktop client sends.</summary>
    private static string CreateNonce() => RandomNumberGenerator.GetInt32(int.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static Uri BuildAuthorizationUri(string pcSign, string codeChallenge, string state)
    {
        List<(string Name, string Value)> parameters =
        [
            ("client_id", ClientId),
            ("sbiod_enabled", "true"),
            ("code_challenge", codeChallenge),
            ("code_challenge_method", "S256"),
            ("redirect_uri", RedirectUri),
            ("display", Display),
            ("locale", "en_US"),
            ("pc_sign", pcSign),
            ("nonce", CreateNonce()),
            ("response_type", "code"),
            ("state", state),
        ];
        return new Uri(AuthBase + "/connect/auth?" + Form(parameters));
    }

    /// <summary>True for the client's registered redirect; the embedded browser cancels it and hands it to <see cref="ParseRedirect"/>.</summary>
    public static bool IsRedirect(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        string.Equals(uri.Scheme, "qrc", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(uri.Host) &&
        string.Equals(uri.AbsolutePath, "/html/login_successful.html", StringComparison.OrdinalIgnoreCase);

    public static Redirect ParseRedirect(string value)
    {
        if (!IsRedirect(value)) throw new EaAuthException("The authorization redirect does not match the registered URI.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, item) in ResponseParameters(new Uri(value)))
        {
            if (!values.TryAdd(name, item))
                throw new EaAuthException("The authorization redirect contains duplicate parameters.");
        }
        string? One(string name) => values.TryGetValue(name, out var found) ? found : null;
        var result = new Redirect(One("code"), One("error"), One("error_code"), One("state"));
        if (string.IsNullOrEmpty(result.Code) && result.Error is null)
            throw new EaAuthException("The authorization redirect has neither a code nor an error.");
        return result;
    }

    /// <summary>The parameters of an authorization response; EA may return them in the query or in the fragment.</summary>
    internal static (string Name, string Value)[] ResponseParameters(Uri uri) =>
        (uri.Query.Length > 1 ? uri.Query[1..] : uri.Fragment.TrimStart('#'))
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Select(pair => (Decode(pair[0]), pair.Length > 1 ? Decode(pair[1]) : ""))
            .ToArray();

    public static IReadOnlyList<KeyValuePair<string, string>> CodeTokenForm(string code, string verifier, string clientSecret) =>
    [
        new("client_id", ClientId),
        new("client_secret", clientSecret),
        new("code", code),
        new("grant_type", "authorization_code"),
        new("code_verifier", verifier),
        new("redirect_uri", RedirectUri),
    ];

    public static IReadOnlyList<KeyValuePair<string, string>> RefreshTokenForm(string refreshToken, string clientSecret) =>
    [
        new("client_id", ClientId),
        new("client_secret", clientSecret),
        new("refresh_token", refreshToken),
        new("grant_type", "refresh_token"),
    ];

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    private static string Form(IEnumerable<(string Name, string Value)> parameters) =>
        string.Join("&", parameters.Select(pair => Uri.EscapeDataString(pair.Name) + "=" + Uri.EscapeDataString(pair.Value)));
}
