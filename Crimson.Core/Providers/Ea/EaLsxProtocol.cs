using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Crimson.Providers.Ea;

internal static class EaLsxProtocol
{
    private static readonly byte[] s_challengeKey = Enumerable.Range(0, 16).Select(value => (byte)value).ToArray();
    public static string EncryptChallenge(string value) => Convert.ToHexStringLower(Encrypt(Encoding.ASCII.GetBytes(value), s_challengeKey));
    /// <summary>The key of the messages after the handshake. SDKs before version 3 keep using the challenge key.</summary>
    public static byte[] CodecKey(string? version, string response)
    {
        if (version == "2") return s_challengeKey;
        static uint Next(uint seed) => unchecked(seed * 214013 + 2531011);
        var seed = Next(7);
        seed = (uint)((response[0] << 8) + response[1]) + ((seed >> 16) & 0x7FFF);
        var key = new byte[16];
        for (var index = 0; index < key.Length; index++) { seed = Next(seed); key[index] = (byte)((seed >> 16) & 0x7FFF); }
        return key;
    }
    public static bool CheckChallenge(XElement response, string challenge, IReadOnlySet<string> contentIds)
    {
        var identities = response.Elements("ContentId").ToArray();
        var key = (string?)response.Attribute("key");
        if (key is not { Length: 32 } || !key.All(char.IsAsciiHexDigit) || identities.Length != 1 ||
            !contentIds.Contains(identities[0].Value)) return false;
        try
        {
            var plain = Decrypt(Convert.FromHexString((string?)response.Attribute("response") ?? ""), s_challengeKey);
            return CryptographicOperations.FixedTimeEquals(plain, Encoding.ASCII.GetBytes(challenge));
        }
        catch (Exception error) when (error is FormatException or CryptographicException) { return false; }
    }
    public static byte[] Encode(byte[] packet, byte[] key) => Encoding.ASCII.GetBytes(Convert.ToHexStringLower(Encrypt(packet, key)) + "\0");
    public static byte[] Decode(byte[] packet, byte[] key) => Decrypt(Convert.FromHexString(Encoding.ASCII.GetString(packet)), key);
    private static byte[] Encrypt(byte[] bytes, byte[] key)
    {
        using var aes = Aes.Create(); aes.Key = key;
        return aes.EncryptEcb(bytes, PaddingMode.PKCS7);
    }
    private static byte[] Decrypt(byte[] bytes, byte[] key)
    {
        using var aes = Aes.Create(); aes.Key = key;
        return aes.DecryptEcb(bytes, PaddingMode.PKCS7);
    }
    public static XElement Parse(byte[] packet)
    {
        using var stream = new MemoryStream(packet);
        using var reader = XmlReader.Create(stream,
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
        var root = XElement.Load(reader);
        if (root.Name != "LSX" || root.Elements().Count() != 1) throw new InvalidDataException("Invalid LSX envelope.");
        return root.Elements().Single();
    }
    public static bool RequestId(string? id) => id is { Length: > 0 and <= 20 } && id.All(char.IsAsciiDigit);
    public static byte[] Packet(XElement envelope, bool terminated = false) =>
        Encoding.UTF8.GetBytes(new XElement("LSX", envelope).ToString(SaveOptions.DisableFormatting) + (terminated ? "\0" : ""));
    public static byte[] Response(string id, XElement body) =>
        Packet(new XElement("Response", new XAttribute("id", id), new XAttribute("sender", "EbisuSDK"), body));
}

/// <summary>What the SDK server fetches from EA on the game's behalf.</summary>
/// <param name="GetAuthCode">Returns a fresh authorization code for the given OAuth client.</param>
/// <param name="ExchangeLicense">Trades the game's SDK ticket for its license; null for titles that do not ask.</param>
/// <param name="ClientRefused">Receives the OAuth client of a request that was turned down because the title does not list it.</param>
public sealed record EaSdkServices(Func<string, CancellationToken, Task<string>> GetAuthCode,
    Func<string, CancellationToken, Task<string>>? ExchangeLicense = null, Func<string, Task>? ClientRefused = null);

internal sealed class EaLsxSession
{
    private readonly EaSession _session;
    private readonly EaOffer _offer;
    private readonly EaInstalledGame _installed;
    private readonly EaTitle _title;
    private readonly EaSdkServices _services;
    private readonly SemaphoreSlim _licenseGate = new(1, 1);
    private (string Ticket, string License)? _license;
    private readonly Dictionary<string, string> _presence;
    private readonly object _sync = new();
    private static readonly string[] s_facilities = ("ACHIEVEMENT ACHIEVEMENT_EVENT CHAT_EVENT INVITE_EVENT BLOCKED_USERS BLOCKED_USER_EVENT " +
        "COMMERCE COMMERCE_EVENT CONTENT DOWNLOAD_EVENT FRIENDS FRIENDS_EVENT IGO IGO_EVENT LOGIN_EVENT ONLINE_STATUS_EVENT " +
        "PERMISSION PRESENCE PRESENCE_EVENT PROFILE_EVENT PROGRESSIVE_INSTALLATION PROGRESSIVE_INSTALLATION_EVENT PROFILE RESOURCES SDK UTILITY GET_USERID XMPP").Split(' ');

    public EaLsxSession(EaSession session, EaOffer offer, EaTitle title, EaInstalledGame installed, EaSdkServices services)
    {
        _session = session; _offer = offer; _title = title; _installed = installed; _services = services;
        _presence = ("UserId Presence RichPresence Title TitleId MultiplayerId Group GroupId SessionId GamePresence").Split(' ')
            .ToDictionary(name => name, _ => "");
        _presence["UserId"] = session.Identity.UserId;
        _presence["Presence"] = "INGAME";
        _presence["Title"] = offer.Title;
        _presence["TitleId"] = offer.OfferId;
        _presence["MultiplayerId"] = offer.MultiplayerId;
    }

    public async Task<byte[]?> ReplyAsync(XElement request, CancellationToken ct)
    {
        var id = (string?)request.Attribute("id");
        if (request.Name != "Request" || (string?)request.Attribute("recipient") != "EbisuSDK" ||
            !EaLsxProtocol.RequestId(id) || request.Elements().Count() != 1) return null;
        var item = request.Elements().Single();
        var answer = IsForeignUser(item) ? Error("Invalid user") : await AnswerAsync(item, ct);
        return answer is null ? null : EaLsxProtocol.Response(id!, answer);
    }
    private bool IsForeignUser(XElement item) =>
        (string?)item.Attribute("UserId") is { } user && user != "0" && user != _session.Identity.UserId;
    /// <summary>
    /// Null for requests Crimson does not implement, such as friends and achievements: the supported games were verified with
    /// those left unanswered, not with an error.
    /// </summary>
    private async Task<XElement?> AnswerAsync(XElement item, CancellationToken ct) => item.Name.LocalName switch
    {
        "GetConfig" => new XElement("GetConfigResponse", s_facilities.Select(name =>
            new XElement("Service", new XAttribute("Name", "EbisuSDK"), new XAttribute("Facility", name)))),
        "GetProfile" => Profile(),
        "GetSetting" => Setting((string?)item.Attribute("SettingId")),
        "GetGameInfo" => GameInfo((string?)item.Attribute("GameInfoId")),
        "GetAllGameInfo" => AllGameInfo(),
        "IsProgressiveInstallationAvailable" => Element("IsProgressiveInstallationAvailableResponse",
            ("ItemId", (string?)item.Attribute("ItemId") ?? ""), ("Available", "false")),
        "GetInternetConnectedState" => Element("InternetConnectedState", ("connected", "1")),
        "GetPresence" => Presence(),
        "SetPresence" => SetPresence(item),
        "SetDownloaderUtilization" => Element("ErrorSuccess", ("Code", "-1576467979"), ("Description", "Downloader utilization is unavailable")),
        "GetAuthCode" => await AuthCodeAsync(item, ct),
        "RequestLicense" when _services.ExchangeLicense is { } exchange => await LicenseAsync(item, exchange, ct),
        _ => null
    };
    private XElement Profile()
    {
        var identity = _session.Identity;
        var geo = string.IsNullOrEmpty(identity.GeoCountry) ? identity.Country : identity.GeoCountry;
        return Element("GetProfileResponse",
            ("UserIndex", "0"), ("UserId", identity.UserId), ("PersonaId", identity.PersonaId), ("Persona", identity.DisplayName),
            ("AvatarId", ""), ("Country", identity.Country), ("GeoCountry", geo), ("CommerceCountry", geo),
            ("CommerceCurrency", Currency(geo)), ("IsUnderAge", Bool(identity.IsUnderage)),
            ("IsSteamSubscriber", Bool(identity.IsSteamSubscriber)), ("IsSubscriber", Bool(identity.IsSubscriber)),
            ("IsTrialSubscriber", "false"), ("SubscriberLevel", identity.IsSubscriber ? identity.SubscriberLevel : "0"),
            ("PlatformDisplayName", ""), ("PlatformUserId", "0"));
    }
    private static string Currency(string country)
    {
        try { return new RegionInfo(country).ISOCurrencySymbol; }
        catch (ArgumentException) { return "USD"; }
    }
    private static XElement? Setting(string? id) => id switch
    {
        "IS_IGO_ENABLED" or "IS_IGO_AVAILABLE" => Element("GetSettingResponse", ("Setting", "false")),
        "ENVIRONMENT" => Element("GetSettingResponse", ("Setting", "production")),
        _ => null
    };
    private XElement? GameInfo(string? id) => id switch
    {
        "FREETRIAL" => Element("GetGameInfoResponse", ("GameInfo", "false")),
        "LANGUAGES" => Element("GetGameInfoResponse", ("GameInfo", string.Join(',', _offer.Locales))),
        _ => null
    };
    private XElement AllGameInfo()
    {
        var release = _offer.ReleaseDate.Length >= 19 ? _offer.ReleaseDate[..19] : "0000-00-00T00:00:00";
        return Element("GetAllGameInfoResponse", ("UpToDate", Bool(_installed.Version == _offer.Version)),
            ("Languages", string.Join(',', _offer.Locales)), ("FreeTrial", "false"), ("FullGamePurchased", "true"),
            ("FullGameReleased", "true"), ("FullGameReleaseDate", release), ("Expiration", "0000-00-00T00:00:00"),
            ("SystemTime", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)), ("HasExpiration", "false"),
            ("InstalledVersion", _installed.Version), ("InstalledLanguage", _installed.Locale), ("AvailableVersion", _offer.Version),
            ("DisplayName", _offer.Title), ("MaxGroupSize", "16"), ("EntitlementSource", "EA"));
    }
    private XElement Presence()
    {
        lock (_sync) return new XElement("GetPresenceResponse", _presence.Select(pair => new XAttribute(pair.Key, pair.Value)));
    }
    private XElement SetPresence(XElement item)
    {
        lock (_sync)
            foreach (var field in new[] { "Presence", "RichPresence", "SessionId", "GamePresence" })
                if ((string?)item.Attribute(field) is { } value) _presence[field] = value;
        return Element("ErrorSuccess", ("Code", "0"), ("Description", ""));
    }
    private async Task<XElement> AuthCodeAsync(XElement item, CancellationToken ct)
    {
        var client = (string?)item.Attribute("ClientId") ?? "";
        if (!_title.AuthClients.Contains(client, StringComparer.Ordinal))
        {
            if (_services.ClientRefused is { } refused) await refused(client);
            return Error("Unsupported authorization parameters");
        }
        if (!string.IsNullOrEmpty((string?)item.Attribute("Scope"))) return Error("Unsupported authorization parameters");
        try { return Element("AuthCode", ("value", await _services.GetAuthCode(client, ct))); }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or EaAuthException || IsTimeout(error, ct))
        {
            return Error("EA authorization failed");
        }
    }
    private async Task<XElement> LicenseAsync(XElement item, Func<string, CancellationToken, Task<string>> exchange, CancellationToken ct)
    {
        var ticket = (string?)item.Attribute("RequestTicket");
        if (ticket is not { Length: > 0 and <= 4000 } || ticket.Any(char.IsControl) ||
            (string?)item.Attribute("UserId") != _session.Identity.UserId) return Error("Invalid license request");
        await _licenseGate.WaitAsync(ct);
        try
        {
            // The game repeats a request until it is answered; EA is asked once per ticket.
            if (_license?.Ticket != ticket) _license = (ticket, await exchange(ticket, ct));
            return Element("RequestLicenseResponse", ("License", _license.Value.License));
        }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or EaAuthException or InvalidDataException || IsTimeout(error, ct))
        {
            return Error("EA license request failed");
        }
        finally { _licenseGate.Release(); }
    }
    /// <summary>A slow EA service fails the one request; cancelling the session still ends the connection.</summary>
    private static bool IsTimeout(Exception error, CancellationToken ct) => error is OperationCanceledException && !ct.IsCancellationRequested;
    private static XElement Error(string description) => Element("ErrorSuccess", ("Code", "-1"), ("Description", description));
    private static XElement Element(string name, params (string Name, string Value)[] attributes) =>
        new(name, attributes.Select(pair => new XAttribute(pair.Name, pair.Value)));
    private static string Bool(bool value) => value ? "true" : "false";
}
