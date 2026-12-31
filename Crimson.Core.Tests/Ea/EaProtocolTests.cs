using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaProtocolTests
{
    [Fact]
    public void Lsx_challenge_and_codec_match_the_reference_protocol()
    {
        var encrypted = EaLsxProtocol.EncryptChallenge("0123456789abcdef0123456789abcdef");
        Assert.Equal("281567ab2f4cf0d73d3198225b8b8393281567ab2f4cf0d73d3198225b8b8393954f64f2e4e86e9eee82d20216684899", encrypted);
        Assert.Equal("ecd405e46537b784a655f53b6897dbc8", Convert.ToHexStringLower(EaLsxProtocol.CodecKey("3", encrypted)));
    }

    [Fact]
    public async Task Lsx_authenticates_then_handles_split_and_coalesced_frames_with_fresh_game_codes()
    {
        var codes = 0;
        (IPEndPoint Local, IPEndPoint Remote)? checkedConnection = null;
        var offer = EaTestContext.Offer with { ContentId = EaTitles.BfnContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), [],
            Codes(_ => "synthetic-code-" + Interlocked.Increment(ref codes)), (local, remote) =>
            {
                checkedConnection = (local, remote);
                return true;
            }, port: 0, secondaryPort: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        var stream = client.GetStream();
        var challenge = EaLsxProtocol.Parse(await Frame(stream, timeout.Token));
        var proof = Challenge((string)challenge.Element("Challenge")!.Attribute("key")!, offer.OfferId);
        await stream.WriteAsync(proof.AsMemory(0, 7), timeout.Token);
        await stream.WriteAsync(proof.AsMemory(7), timeout.Token);
        var accepted = EaLsxProtocol.Parse(await Frame(stream, timeout.Token));
        var codec = EaLsxProtocol.CodecKey("3", (string)accepted.Element("ChallengeAccepted")!.Attribute("response")!);
        var profile = Request("2", new XElement("GetProfile", new XAttribute("UserId", "0")), codec);
        var auth = new XElement("GetAuthCode", new XAttribute("UserId", "test-user"), new XAttribute("ClientId", "PVZGW3-PC-SERVER-BLAZE"));
        await stream.WriteAsync(profile.Concat(Request("3", auth, codec)).Concat(Request("4", auth, codec)).ToArray(), timeout.Token);
        var profileReply = EaLsxProtocol.Parse(EaLsxProtocol.Decode(await Frame(stream, timeout.Token), codec));
        Assert.Equal("Synthetic Player", (string?)profileReply.Element("GetProfileResponse")!.Attribute("Persona"));
        var first = EaLsxProtocol.Parse(EaLsxProtocol.Decode(await Frame(stream, timeout.Token), codec));
        var second = EaLsxProtocol.Parse(EaLsxProtocol.Decode(await Frame(stream, timeout.Token), codec));
        Assert.Equal("synthetic-code-1", (string?)first.Element("AuthCode")!.Attribute("value"));
        Assert.Equal("synthetic-code-2", (string?)second.Element("AuthCode")!.Attribute("value"));
        Assert.Equal(server.Port, checkedConnection!.Value.Local.Port);
        var clientEndPoint = (IPEndPoint)client.Client.LocalEndPoint!;
        Assert.Equal(IPAddress.Loopback, checkedConnection.Value.Remote.Address);
        Assert.Equal(clientEndPoint.Port, checkedConnection.Value.Remote.Port);
    }

    [Fact]
    public async Task Lsx_closes_connections_from_foreign_processes_before_the_challenge()
    {
        var codes = 0;
        var offer = EaTestContext.Offer with { ContentId = EaTitles.BfnContentId };
        var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), [],
            Codes(_ => "synthetic-code-" + Interlocked.Increment(ref codes)), (_, _) => false, port: 0, secondaryPort: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var port in new[] { server.Port, server.SecondaryPort })
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token);
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], timeout.Token));
        }
        Assert.False(server.Completion.IsCompleted);
        Assert.Equal(0, codes);
        await server.DisposeAsync();
        await server.DisposeAsync();
        Assert.True(server.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Lsx_secondary_connections_have_their_own_limit_and_never_block_the_game_client()
    {
        var offer = EaTestContext.Offer with { ContentId = EaTitles.BfnContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), [],
            Codes(_ => "unused"), (_, _) => true, port: 0, secondaryPort: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var drains = new List<TcpClient>();
        try
        {
            for (var index = 0; index < 4; index++)
            {
                var drain = new TcpClient();
                drains.Add(drain);
                await drain.ConnectAsync(IPAddress.Loopback, server.SecondaryPort, timeout.Token);
            }
            using var excess = new TcpClient();
            await excess.ConnectAsync(IPAddress.Loopback, server.SecondaryPort, timeout.Token);
            Assert.Equal(0, await excess.GetStream().ReadAsync(new byte[1], timeout.Token));
            using var game = new TcpClient();
            await game.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
            var challenge = EaLsxProtocol.Parse(await Frame(game.GetStream(), timeout.Token));
            Assert.NotNull(challenge.Element("Challenge"));
        }
        finally
        {
            foreach (var drain in drains) drain.Dispose();
        }
    }

    [Fact]
    public async Task Malformed_Lsx_clients_are_closed_without_stopping_the_listener()
    {
        var offer = EaTestContext.Offer with { ContentId = EaTitles.BfnContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), [],
            Codes(_ => "unused"), (_, _) => true, port: 0, secondaryPort: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        var stream = client.GetStream();
        await Frame(stream, timeout.Token);
        await stream.WriteAsync(Encoding.UTF8.GetBytes("<wrong/>\0"), timeout.Token);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
        Assert.False(server.Completion.IsCompleted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lsx_rejects_wrong_challenge_proofs_and_foreign_content(bool wrongProof)
    {
        var offer = EaTestContext.Offer with { ContentId = EaTitles.BfnContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), [],
            Codes(_ => throw new InvalidOperationException("An unauthenticated client requested a code.")), (_, _) => true, port: 0, secondaryPort: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        var stream = client.GetStream();
        var challenge = EaLsxProtocol.Parse(await Frame(stream, timeout.Token));
        await stream.WriteAsync(Challenge(wrongProof ? new string('0', 32) : (string)challenge.Element("Challenge")!.Attribute("key")!,
            wrongProof ? offer.OfferId : "another-offer"), timeout.Token);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
        Assert.False(server.GameConnected.IsCompleted);
    }

    [Fact]
    public async Task Each_title_gets_codes_only_for_its_own_clients_and_may_present_any_package_content_id()
    {
        var offer = EaTestContext.Offer with { ContentId = EaTitles.Bf4ContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), ["1007077"],
            Codes(client => "code-for-" + client), (_, _) => true, port: 0, secondaryPort: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        var codec = await Connect(client, server, "1007077", timeout.Token);
        await server.GameConnected.WaitAsync(timeout.Token);
        foreach (var name in new[] { "GOS-BlazeServer-BF4-PC", "battlelog", "sparta-backend-as-user-pc" })
            Assert.Equal("code-for-" + name, (string?)(await Ask(client, codec, AuthCode(name), timeout.Token)).Element("AuthCode")!.Attribute("value"));
        Assert.Equal("-1", (string?)(await Ask(client, codec, AuthCode("PVZGW3-PC-SERVER-BLAZE"), timeout.Token)).Element("ErrorSuccess")!.Attribute("Code"));
        // Not implemented: left unanswered, and the next request still works.
        await client.GetStream().WriteAsync(Request("9", new XElement("QueryFriends"), codec), timeout.Token);
        Assert.NotNull((await Ask(client, codec, new XElement("GetProfile"), timeout.Token)).Element("GetProfileResponse"));
    }

    [Fact]
    public async Task A_repeated_license_request_asks_EA_once_and_a_foreign_user_gets_none()
    {
        var tickets = new List<string>();
        var services = new EaSdkServices((_, _) => Task.FromResult("unused"), (ticket, _) =>
        {
            tickets.Add(ticket);
            return Task.FromResult("token-for-" + ticket);
        });
        var offer = EaTestContext.Offer with { ContentId = EaTitles.UnravelTwoContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), [], services, (_, _) => true, port: 0, secondaryPort: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        var codec = await Connect(client, server, offer.ContentId, timeout.Token);
        XElement License(string user) => new("RequestLicense", new XAttribute("UserId", user),
            new XAttribute("RequestTicket", "ticket"), new XAttribute("TicketEngine", "0"));
        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Equal("token-for-ticket", (string?)(await Ask(client, codec, License("test-user"), timeout.Token))
                .Element("RequestLicenseResponse")!.Attribute("License"));
        Assert.NotNull((await Ask(client, codec, License("someone-else"), timeout.Token)).Element("ErrorSuccess"));
        Assert.Equal(["ticket"], tickets);
    }

    [Theory]
    [InlineData("test-user", "machine", true)]
    [InlineData("other-user", "machine", false)]
    [InlineData("test-user", "other-machine", false)]
    public void A_game_token_is_read_only_from_a_license_issued_for_this_request(string user, string machine, bool valid)
    {
        var key = Enumerable.Range(1, 16).Select(value => (byte)value).ToArray();
        using var aes = Aes.Create();
        aes.Key = key;
        var body = aes.EncryptCbc(Encoding.UTF8.GetBytes(
            "<License xmlns=\"urn:test\"><ContentId>1035049</ContentId><UserId>test-user</UserId><MachineHash>machine</MachineHash><GameToken>issued</GameToken></License>"),
            new byte[16]);
        var signed = new EaSignedLicense(EaTitles.UnravelTwoContentId, body, [1]);
        if (valid) Assert.Equal("issued", EaLicenseService.ReadGameToken(signed, user, machine, key));
        else Assert.Throws<InvalidDataException>(() => EaLicenseService.ReadGameToken(signed, user, machine, key));
        Assert.Throws<InvalidDataException>(() => EaLicenseService.ReadGameToken(signed, user, machine, new byte[16]));
    }

    [Fact]
    public void License_verification_requires_a_valid_der_signature_and_preserves_the_signed_body()
    {
        using var key = DSA.Create(1024);
        var body = Encoding.UTF8.GetBytes("synthetic signed license body");
        var signature = key.SignData(body, HashAlgorithmName.SHA1, DSASignatureFormat.Rfc3279DerSequence);
        Assert.True(EaLicenseService.Verify(body, signature, key.ExportParameters(false)));
        Assert.False(EaLicenseService.Verify(body.Concat(new byte[] { 0 }).ToArray(), signature, key.ExportParameters(false)));
        Assert.False(EaLicenseService.Verify(body, signature));
        var signed = new EaSignedLicense("test", body, signature);
        var dlf = signed.ToDlf(EaMachineBinding.Fingerprint);
        Assert.Equal(signature, dlf[..signature.Length]);
        Assert.All(dlf[signature.Length..65], value => Assert.Equal(0, value));
        Assert.Equal(body, dlf[65..]);

        var accessDrm = signed.ToDlf(EaMachineBinding.AccessDrm);
        var end = Array.IndexOf(accessDrm, (byte)0);
        Assert.Equal(signature, Convert.FromBase64String(Encoding.ASCII.GetString(accessDrm, 0, end)));
        Assert.Equal(body, accessDrm[(end + 1)..]);
    }

    [Fact]
    public async Task Battlefield_3_starts_its_campaign_and_joins_although_its_package_names_no_launcher()
    {
        await using var context = new EaTestContext();
        Directory.CreateDirectory(Path.Combine(context.GameRoot, "__Installer"));
        File.WriteAllText(Path.Combine(context.GameRoot, "__Installer", "installerdata.xml"),
            """<game gameVersion="1.6.0.1" manifestVersion="2.1"><contentIDs><contentID>70619</contentID><contentID>71067</contentID></contentIDs></game>""");
        var offer = EaTestContext.Offer with { ContentId = EaTitles.Bf3ContentId };
        var installed = new EaInstalledGame
        { OfferId = "test-offer", InstallPath = context.GameRoot, ManifestPath = "__Installer/installerdata.xml", Locale = "en_US" };

        Assert.Throws<EaLaunchException>(() => EaLaunch.Resolve(offer, installed));
        File.WriteAllText(Path.Combine(context.GameRoot, "bf3.exe"), "");
        var plan = EaLaunch.Resolve(offer, installed);
        Assert.Equal(("bf3.exe", "-webMode SPOFFLINE"), (Path.GetFileName(plan.Executable), plan.Arguments));

        Assert.Throws<EaLaunchException>(() => EaLaunch.Resolve(offer, installed, "-webMode MP"));
        File.WriteAllText(Path.Combine(context.GameRoot, "BF3WebHelper.exe"), "");
        var join = EaLaunch.Resolve(offer, installed, "-webMode MP");
        Assert.Equal(("BF3WebHelper.exe", "-webMode MP"), (Path.GetFileName(join.Executable), join.Arguments));
    }

    [Fact]
    public async Task The_full_game_starts_even_when_its_package_lists_the_trial_first()
    {
        await using var context = new EaTestContext();
        Directory.CreateDirectory(Path.Combine(context.GameRoot, "__Installer"));
        File.WriteAllText(Path.Combine(context.GameRoot, "__Installer", "installerdata.xml"), EaTestContext.Manifest
            .Replace("<contentID>1019521</contentID>", $"<contentID>{EaTitles.NfsPaybackContentId}</contentID>")
            .Replace("<runtime>", "<runtime><launcher uid=\"1-2\"><filePath>GameTrial.exe</filePath><trial>1</trial></launcher>"));
        File.WriteAllText(Path.Combine(context.GameRoot, "GameTrial.exe"), "");
        File.WriteAllText(Path.Combine(context.GameRoot, "game.exe"), "");
        var plan = EaLaunch.Resolve(EaTestContext.Offer with { ContentId = EaTitles.NfsPaybackContentId }, new EaInstalledGame
        { OfferId = "test-offer", InstallPath = context.GameRoot, ManifestPath = "__Installer/installerdata.xml", Locale = "en_US" });
        Assert.Equal("game.exe", Path.GetFileName(plan.Executable));
    }

    [Fact]
    public async Task A_slow_EA_service_fails_the_request_but_not_the_games_connection()
    {
        var services = new EaSdkServices((_, _) => throw new TaskCanceledException("timeout"), (_, _) => throw new TaskCanceledException("timeout"));
        var offer = EaTestContext.Offer with { ContentId = EaTitles.Bf4ContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), [], services, (_, _) => true, port: 0, secondaryPort: 0);
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var codec = await Connect(client, server, EaTitles.Bf4ContentId, timeout.Token);
        var license = new XElement("RequestLicense", new XAttribute("UserId", "test-user"), new XAttribute("RequestTicket", "ticket"));
        foreach (var request in new[] { AuthCode("battlelog"), license })
            Assert.Equal("-1", (string?)(await Ask(client, codec, request, timeout.Token)).Element("ErrorSuccess")!.Attribute("Code"));
        Assert.NotNull((await Ask(client, codec, new XElement("GetProfile"), timeout.Token)).Element("GetProfileResponse"));
    }

    [Fact]
    public async Task Lsx_serves_version_2_games_with_the_fixed_key()
    {
        var offer = EaTestContext.Offer with { ContentId = EaTitles.NfsRivalsContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, EaTitles.Find(offer.ContentId)!, Installed(), [], Codes(_ => ""), (_, _) => true, port: 0, secondaryPort: 0);
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Connect(client, server, EaTitles.NfsRivalsContentId, timeout.Token, version: "2");
        var reply = await Ask(client, Convert.FromHexString("000102030405060708090a0b0c0d0e0f"), new XElement("GetProfile"), timeout.Token);
        Assert.NotNull(reply.Element("GetProfileResponse"));
    }

    [Fact]
    public async Task A_sign_in_with_an_unlisted_client_is_refused_and_reported()
    {
        var refused = new List<string>();
        var services = new EaSdkServices((_, _) => Task.FromResult("code"), ClientRefused: client => { refused.Add(client); return Task.CompletedTask; });
        var title = new EaTitle("unlisted") { UsesSdk = true, Untested = true };
        await using var server = new EaLsxServer(EaTestContext.Session(), EaTestContext.Offer with { ContentId = "unlisted" }, title, Installed(), [],
            services, (_, _) => true, port: 0, secondaryPort: 0);
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var codec = await Connect(client, server, "unlisted", timeout.Token);
        Assert.Equal("-1", (string?)(await Ask(client, codec, AuthCode("SOME-GAME-PC"), timeout.Token)).Element("ErrorSuccess")!.Attribute("Code"));
        Assert.Equal(["SOME-GAME-PC"], refused);
    }

    private static EaSdkServices Codes(Func<string, string> code) => new((client, _) => Task.FromResult(code(client)));
    private static XElement AuthCode(string client) => new("GetAuthCode", new XAttribute("UserId", "test-user"), new XAttribute("ClientId", client));
    private static async Task<byte[]> Connect(TcpClient client, EaLsxServer server, string contentId, CancellationToken ct, string version = "3")
    {
        await client.ConnectAsync(IPAddress.Loopback, server.Port, ct);
        var challenge = EaLsxProtocol.Parse(await Frame(client.GetStream(), ct));
        await client.GetStream().WriteAsync(Challenge((string)challenge.Element("Challenge")!.Attribute("key")!, contentId, version), ct);
        var accepted = EaLsxProtocol.Parse(await Frame(client.GetStream(), ct));
        return EaLsxProtocol.CodecKey(version, (string)accepted.Element("ChallengeAccepted")!.Attribute("response")!);
    }
    private static async Task<XElement> Ask(TcpClient client, byte[] codec, XElement body, CancellationToken ct)
    {
        await client.GetStream().WriteAsync(Request("5", body, codec), ct);
        return EaLsxProtocol.Parse(EaLsxProtocol.Decode(await Frame(client.GetStream(), ct), codec));
    }
    private static EaInstalledGame Installed() => new()
    {
        OfferId = "test-offer", InstallPath = Path.GetTempPath(), ManifestPath = "__Installer/installerdata.xml", Locale = "en_US", Version = "1.0"
    };
    private static byte[] Challenge(string key, string content, string version = "3") => EaLsxProtocol.Packet(new XElement("Request", new XAttribute("id", "1"),
        new XElement("ChallengeResponse", new XAttribute("version", version), new XAttribute("response", EaLsxProtocol.EncryptChallenge(key)),
            new XAttribute("key", "0123456789abcdef0123456789abcdef"), new XElement("ContentId", content))), terminated: true);
    private static byte[] Request(string id, XElement body, byte[] codec) => EaLsxProtocol.Encode(
        EaLsxProtocol.Packet(new XElement("Request", new XAttribute("id", id), new XAttribute("recipient", "EbisuSDK"), body)), codec);
    private static async Task<byte[]> Frame(NetworkStream stream, CancellationToken ct)
    {
        using var result = new MemoryStream();
        var value = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(value, ct);
            if (value[0] == 0) return result.ToArray();
            result.WriteByte(value[0]);
        }
    }
}
