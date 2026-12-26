using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers.Ea;

namespace Crimson.Core.Tests.Ea;

public sealed class EaBattlelogTests
{
    private const string Origin = "https://battlelog.battlefield.com";
    private static readonly EaBattlelogOffer Ready = new("OFB-EAST:1", EaTitles.Bf4ContentId, "Battlefield 4", "1.0", CanLaunch: true, Running: false);

    private static async Task<(HttpStatusCode Status, JsonElement? Body, HttpResponseHeaders Headers)> Send(int port, string path,
        HttpMethod? method = null, string? origin = Origin, string? host = null)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (host is not null) request.Headers.Host = host;
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? null : JsonDocument.Parse(text).RootElement, response.Headers);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("https://evil.example", null)]
    [InlineData("https://battlelog.battlefield.com.evil.example", null)]
    [InlineData(Origin, "rebound.example")]
    public async Task Only_Battlelogs_own_pages_get_an_answer(string? origin, string? host)
    {
        var launched = false;
        await using var server = new EaBattlelogServer((_, _) => [Ready], (_, _) => { launched = true; return Task.FromResult(true); }, 0);
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Options })
        {
            var reply = await Send(server.Port, "/game/launch?offerIds=OFB-EAST:1&cmdParams=x", method, origin, host);
            Assert.Equal(HttpStatusCode.NotFound, reply.Status);
            Assert.False(reply.Headers.Contains("Access-Control-Allow-Origin"));
        }
        Assert.False(launched);
    }

    [Fact]
    public async Task A_join_passes_the_parameters_on_and_reports_the_real_result()
    {
        var launch = new TaskCompletionSource<bool>();
        (string Offer, string Parameters)? received = null;
        await using var server = new EaBattlelogServer((_, ids) => ids.Contains(Ready.OfferId) ? [Ready] : [],
            (offer, parameters) => { received = (offer, parameters); return launch.Task; }, 0) { StatusWait = TimeSpan.FromMilliseconds(50) };
        Assert.Equal(HttpStatusCode.NoContent, (await Send(server.Port, "/game/launch", HttpMethod.Options)).Status);
        const string join = "/game/launch?offerIds=OFB-EAST%3A1&cmdParams=-webMode%20MP%20-loginToken%20a%2Bb%3D";
        var begun = await Send(server.Port, join, HttpMethod.Post);
        Assert.Equal(HttpStatusCode.Accepted, begun.Status);
        Assert.Equal(Origin, Assert.Single(begun.Headers.GetValues("Access-Control-Allow-Origin")));
        var status = new Uri(begun.Body!.Value.GetProperty("statuslink").GetString()!).AbsolutePath;

        Assert.Equal(HttpStatusCode.GatewayTimeout, (await Send(server.Port, status)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(server.Port, join, HttpMethod.Post)).Status);
        launch.SetResult(false);
        Assert.Equal("GAME_LAUNCH_FAILED", (await Send(server.Port, status)).Body!.Value.GetProperty("status").GetString());
        Assert.Equal((Ready.OfferId, "-webMode MP -loginToken a+b="), received);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(server.Port, "/game/launch/status/unknown")).Status);
    }

    [Theory]
    [InlineData("offerIds=OFB-EAST:1&cmdParams=a%0Ab", 400)]
    [InlineData("offerIds=OFB-EAST:1&cmdParams=a&cmdParams=b", 400)]
    [InlineData("offerIds=OFB-EAST:1", 400)]
    [InlineData("cmdParams=a", 400)]
    [InlineData("offerIds=other&cmdParams=a", 404)]
    public async Task Unusable_launch_requests_start_nothing(string query, int status)
    {
        var launched = false;
        await using var server = new EaBattlelogServer((_, ids) => ids.Contains(Ready.OfferId) ? [Ready] : [],
            (_, _) => { launched = true; return Task.FromResult(true); }, 0);
        Assert.Equal(status, (int)(await Send(server.Port, "/game/launch?" + query, HttpMethod.Post)).Status);
        Assert.False(launched);
    }

    [Theory]
    [InlineData(true, false, "INSTALLED", "READY_TO_PLAY")]
    [InlineData(true, true, "INSTALLED", "PLAYING")]
    [InlineData(false, false, "UNKNOWN", "NOT_PLAYABLE")]
    public async Task Game_status_tells_Battlelog_whether_it_can_join(bool canLaunch, bool running, string state, string play)
    {
        await using var server = new EaBattlelogServer((master, _) => master == "76889" ? [Ready with { CanLaunch = canLaunch, Running = running }] : [],
            (_, _) => Task.FromResult(true), 0);
        var offer = Assert.Single((await Send(server.Port, "/game/status?masterTitleId=76889")).Body!.Value.GetProperty("offers").EnumerateArray());
        Assert.Equal((state, play), (offer.GetProperty("state").GetString(), offer.GetProperty("playState").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(server.Port, "/game/status?masterTitleId=1")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(server.Port, "/game/status")).Status);
    }

    [Fact]
    public async Task A_stopped_bridge_frees_its_port_at_once()
    {
        var server = new EaBattlelogServer((_, _) => [Ready], (_, _) => Task.FromResult(true), 0);
        var port = server.Port;
        var stopping = server.DisposeAsync();
        await using var next = new EaBattlelogServer((_, _) => [Ready], (_, _) => Task.FromResult(true), port);
        await stopping;
        Assert.Equal(HttpStatusCode.OK, (await Send(port, "/ping")).Status);
    }

    [Fact]
    public async Task The_bridge_runs_only_while_a_Battlelog_game_is_installed_for_the_connected_account()
    {
        await using var context = new EaTestContext();
        await context.Connect();
        var cached = await context.Catalog.Get();
        await EaCatalogTests.WriteCache(context, cached with { Offers = [cached.Offers[0] with { ContentId = EaTitles.Bf4ContentId }] });
        var catalog = new EaCatalog(context.Auth, context.Api, context.ProviderRoot, context.Protector);
        var runtime = new Runtime();
        var library = new EaLibrary(context.Auth, catalog, context.Installed, runtime, Serilog.Core.Logger.None);
        await using var bridge = new EaBattlelog(context.Auth, catalog, library, Serilog.Core.Logger.None, port: 0);
        await library.GetLibraryData();
        Assert.Equal(0, bridge.Port);

        Install(context.GameRoot);
        await context.Installed.Save(new EaInstalledGame
        { OfferId = "test-offer", InstallPath = context.GameRoot, ManifestPath = "__Installer/installerdata.xml", Locale = "en_US" }, CancellationToken.None);
        Assert.NotEqual(0, bridge.Port);
        var begun = await Send(bridge.Port, "/game/launch?offerIds=test-offer&cmdParams=-join", HttpMethod.Post);
        var status = await Send(bridge.Port, new Uri(begun.Body!.Value.GetProperty("statuslink").GetString()!).AbsolutePath);
        Assert.Equal("GAME_LAUNCH_SUCCESS", status.Body!.Value.GetProperty("status").GetString());
        Assert.Equal("-join", runtime.Arguments);

        await context.Auth.Logout();
        Assert.Equal(0, bridge.Port);
    }

    [Fact]
    public async Task Battlefield_4_opens_its_own_menu_unless_Battlelog_joins_a_server()
    {
        await using var context = new EaTestContext();
        Install(context.GameRoot);
        var installed = new EaInstalledGame
        { OfferId = "test-offer", InstallPath = context.GameRoot, ManifestPath = "__Installer/installerdata.xml", Locale = "en_US" };
        var offer = EaTestContext.Offer with { ContentId = EaTitles.Bf4ContentId };

        var menu = EaLaunch.Resolve(offer, installed);
        Assert.Equal(("bf4.exe", ""), (Path.GetFileName(menu.Executable), menu.Arguments));
        var join = EaLaunch.Resolve(offer, installed, "-loginToken secret");
        Assert.Equal(("BFLauncher.exe", "-package -loginToken secret"), (Path.GetFileName(join.Executable), join.Arguments));
        Assert.DoesNotContain("secret", join.ToString());
        Assert.Throws<EaLaunchException>(() => EaLaunch.Resolve(EaTestContext.Offer, installed, "-loginToken secret"));
    }

    private static void Install(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "__Installer"));
        File.WriteAllText(Path.Combine(root, "__Installer", "installerdata.xml"), EaTestContext.Manifest
            .Replace("<contentID>1019521</contentID>", "<contentID>1011577</contentID><contentID>1007077</contentID>")
            .Replace("<filePath>game.exe</filePath>", "<filePath>[HKEY_LOCAL_MACHINE\\SOFTWARE\\EA Games\\Battlefield 4\\Install Dir]BFLauncher.exe</filePath><parameters>-package</parameters>"));
        File.WriteAllText(Path.Combine(root, "bf4.exe"), "");
        File.WriteAllText(Path.Combine(root, "BFLauncher.exe"), "");
    }

    private sealed class Runtime : IEaRuntime
    {
        internal string? Arguments { get; private set; }
        public Task<IEaRunningGame> Start(EaSession session, EaOffer offer, EaInstalledGame installed, string? battlelogArguments, CancellationToken ct)
        {
            Arguments = battlelogArguments;
            return Task.FromResult<IEaRunningGame>(new Running());
        }
    }
    private sealed class Running : IEaRunningGame
    {
        public Task Completion { get; } = new TaskCompletionSource().Task;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
