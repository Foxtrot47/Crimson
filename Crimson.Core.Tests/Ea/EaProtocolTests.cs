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
        Assert.Equal("ecd405e46537b784a655f53b6897dbc8", Convert.ToHexStringLower(EaLsxProtocol.CodecKey(encrypted)));
    }

    [Fact]
    public async Task Lsx_authenticates_then_handles_split_and_coalesced_frames_with_fresh_game_codes()
    {
        var codes = 0;
        (IPEndPoint Local, IPEndPoint Remote)? checkedConnection = null;
        var offer = EaTestContext.Offer with { ContentId = EaLaunch.BfnContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, Installed(),
            _ => Task.FromResult("synthetic-code-" + Interlocked.Increment(ref codes)), (local, remote) =>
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
        var codec = EaLsxProtocol.CodecKey((string)accepted.Element("ChallengeAccepted")!.Attribute("response")!);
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
        var offer = EaTestContext.Offer with { ContentId = EaLaunch.BfnContentId };
        var server = new EaLsxServer(EaTestContext.Session(), offer, Installed(),
            _ => Task.FromResult("synthetic-code-" + Interlocked.Increment(ref codes)), (_, _) => false, port: 0, secondaryPort: 0);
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
        var offer = EaTestContext.Offer with { ContentId = EaLaunch.BfnContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, Installed(),
            _ => Task.FromResult("unused"), (_, _) => true, port: 0, secondaryPort: 0);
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
        var offer = EaTestContext.Offer with { ContentId = EaLaunch.BfnContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, Installed(),
            _ => Task.FromResult("unused"), (_, _) => true, port: 0, secondaryPort: 0);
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
        var offer = EaTestContext.Offer with { ContentId = EaLaunch.BfnContentId };
        await using var server = new EaLsxServer(EaTestContext.Session(), offer, Installed(),
            _ => throw new InvalidOperationException("An unauthenticated client requested a code."), (_, _) => true, port: 0, secondaryPort: 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port, timeout.Token);
        var stream = client.GetStream();
        var challenge = EaLsxProtocol.Parse(await Frame(stream, timeout.Token));
        await stream.WriteAsync(Challenge(wrongProof ? new string('0', 32) : (string)challenge.Element("Challenge")!.Attribute("key")!,
            wrongProof ? offer.OfferId : "another-offer"), timeout.Token);
        Assert.Equal(0, await stream.ReadAsync(new byte[1], timeout.Token));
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
        var dlf = new EaSignedLicense("test", body, signature).ToDlf();
        Assert.Equal(signature, dlf[..signature.Length]);
        Assert.All(dlf[signature.Length..65], value => Assert.Equal(0, value));
        Assert.Equal(body, dlf[65..]);
    }

    private static EaInstalledGame Installed() => new()
    {
        OfferId = "test-offer", InstallPath = Path.GetTempPath(), ManifestPath = "__Installer/installerdata.xml", Locale = "en_US", Version = "1.0"
    };
    private static byte[] Challenge(string key, string content) => EaLsxProtocol.Packet(new XElement("Request", new XAttribute("id", "1"),
        new XElement("ChallengeResponse", new XAttribute("response", EaLsxProtocol.EncryptChallenge(key)),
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
