using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Crimson.Core;
using Crimson.Models;
using Serilog;

namespace Crimson.Providers.Ea;

/// <summary>
/// Answers Battlelog's website, which joins servers through the launcher's local web service on port 3215. It listens only while a
/// Battlelog game is installed for the connected account, answers only Battlelog's own pages, and can only start that game.
/// Launch parameters carry join credentials and are never logged.
/// </summary>
public sealed class EaBattlelog : IAsyncDisposable
{
    internal const int DefaultPort = 3215;
    private readonly EaAuthentication _auth;
    private readonly EaCatalog _catalog;
    private readonly EaLibrary _library;
    private readonly ILogger _log;
    private readonly int _port;
    private readonly object _sync = new();
    private EaBattlelogServer? _server;
    private bool _disposed;

    public EaBattlelog(EaAuthentication auth, EaCatalog catalog, EaLibrary library, ILogger log) : this(auth, catalog, library, log, DefaultPort) { }
    internal EaBattlelog(EaAuthentication auth, EaCatalog catalog, EaLibrary library, ILogger log, int port)
    {
        _auth = auth; _catalog = catalog; _library = library; _log = log; _port = port;
        library.LibraryUpdated += _ => Update();
        library.GameStatusUpdated += _ => Update();
        auth.StatusChanged += _ => Update();
        Update();
    }

    /// <summary>Zero while the bridge is off.</summary>
    internal int Port { get { lock (_sync) return _server?.Port ?? 0; } }

    private void Update()
    {
        lock (_sync)
        {
            var wanted = !_disposed && Games().Any(game => game.Game.CanLaunch);
            if (wanted && _server is null)
            {
                try { _server = new EaBattlelogServer(Offers, LaunchAsync, _port); }
                catch (SocketException error)
                {
                    // Another EA client owns the port; the next library change tries again.
                    _log.Warning("EA: the Battlelog bridge could not start ({SocketError})", error.SocketErrorCode);
                }
            }
            else if (!wanted && _server is { } stopped)
            {
                _server = null;
                // Frees the port before returning, so the next update can start the bridge again.
                _ = stopped.DisposeAsync().AsTask();
            }
        }
    }

    private IEnumerable<(EaOffer Offer, EaBattlelogTitle Title, LauncherGame Game)> Games()
    {
        if (_auth.AuthenticationStatus != AuthenticationStatus.LoggedIn) yield break;
        foreach (var offer in _catalog.Snapshot?.Offers ?? [])
            if (EaTitles.Find(offer.ContentId)?.Battlelog is { } title && _library.GetGameInfo(AppName(offer.OfferId)) is { } game &&
                (!offer.IsReplaced || game.LocalAppState is not null))
                yield return (offer, title, game);
    }

    private IReadOnlyList<EaBattlelogOffer> Offers(string masterTitleId, IReadOnlyCollection<string> offerIds) => Games()
        .Where(game => (masterTitleId.Length == 0 || game.Title.MasterTitleId == masterTitleId) &&
            (offerIds.Count == 0 || offerIds.Contains(game.Offer.OfferId)))
        .Select(game => new EaBattlelogOffer(game.Offer.OfferId, game.Offer.ContentId, game.Offer.Title,
            _library.GetGameDetails(AppName(game.Offer.OfferId))?.InstalledVersion ?? "",
            game.Game.CanLaunch, _library.IsRunning(AppName(game.Offer.OfferId)))
        {
            Expansions = game.Game.LocalAppState is { } installed
                ? game.Title.Expansions.Where(expansion => Directory.Exists(Path.Combine(installed.InstallPath, expansion.MapFolder)))
                    .Select(expansion => expansion.OfferId).Concat(InstalledAddons(game.Offer)).ToArray() : []
        }).ToArray();

    private IEnumerable<string> InstalledAddons(EaOffer game) => _library.GetDlcsForGame(AppName(game.OfferId))
        .Where(addon => addon.LocalAppState is { InstallStatus: InstallState.Installed or InstallState.NeedUpdate })
        .Select(addon => addon.Id.LocalId);

    private Task<bool> LaunchAsync(string offerId, string parameters) => _library.LaunchFromBattlelogAsync(AppName(offerId), parameters);
    private static string AppName(string offerId) => new GameId(EaLauncherProvider.ProviderId, offerId).ToString();

    public async ValueTask DisposeAsync()
    {
        EaBattlelogServer? server;
        lock (_sync) { _disposed = true; (server, _server) = (_server, null); }
        if (server is not null) await server.DisposeAsync();
    }
}

internal sealed record EaBattlelogOffer(string OfferId, string ContentId, string Title, string Version, bool CanLaunch, bool Running)
{
    /// <summary>Offers of the expansions installed with the game. They are reported, but never launched.</summary>
    public IReadOnlyList<string> Expansions { get; init; } = [];
}

/// <summary>The loopback HTTP service itself: one request per connection.</summary>
internal sealed class EaBattlelogServer : IAsyncDisposable
{
    private const string Origin = "https://battlelog.battlefield.com";
    private const string CompatibilityVersion = "13.809.0.6322";
    private const int MaximumClients = 16;
    private const int MaximumPings = 20; // what Battlelog sends at once
    private const int MaximumHeaderBytes = 32 * 1024;
    internal const int MaximumTargetLength = 16 * 1024;
    private static readonly TimeSpan s_requestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_pingTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How long a status request waits for a pending launch; Battlelog asks again.</summary>
    internal TimeSpan StatusWait { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>Round trip in milliseconds, or null when the server did not answer.</summary>
    internal Func<IPAddress, Task<long?>> Ping { get; init; } = SendPingAsync;

    private readonly Func<string, IReadOnlyCollection<string>, IReadOnlyList<EaBattlelogOffer>> _offers;
    private readonly Func<string, string, Task<bool>> _launch;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _clients = new(MaximumClients, MaximumClients);
    private readonly TcpListener _listener;
    private readonly Task _accepting;
    private readonly object _sync = new();
    private (string Id, Task<bool> Task)? _operation;

    public EaBattlelogServer(Func<string, IReadOnlyCollection<string>, IReadOnlyList<EaBattlelogOffer>> offers,
        Func<string, string, Task<bool>> launch, int port)
    {
        _offers = offers;
        _launch = launch;
        _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { _listener.Start(MaximumClients); }
        catch { _lifetime.Dispose(); throw; }
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accepting = AcceptAsync();
    }

    public int Port { get; }

    private async Task AcceptAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            try
            {
                await _clients.WaitAsync(_lifetime.Token);
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_lifetime.Token); }
                catch { _clients.Release(); throw; }
                _ = HandleAsync(client);
            }
            catch (SocketException) when (!_lifetime.IsCancellationRequested)
            {
                // A client that resets before it is accepted fails only that accept.
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { return; }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(s_requestTimeout);
                var request = Request.Parse(await ReadHeaderAsync(stream, timeout.Token));
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                await stream.WriteAsync(await RespondAsync(request), _lifetime.Token);
                // Closing with unread input would reset the connection and could discard the response.
                client.Client.Shutdown(SocketShutdown.Send);
                timeout.CancelAfter(s_requestTimeout);
                var rest = new byte[1024];
                while (await stream.ReadAsync(rest, timeout.Token) != 0) { }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            // A malformed or disconnected request ends only its own connection.
        }
        finally { _clients.Release(); }
    }

    private static async Task<string> ReadHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaximumHeaderBytes];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count), ct);
            if (read == 0) throw new EndOfStreamException();
            var searched = Math.Max(0, count - 3);
            count += read;
            var end = buffer.AsSpan(searched, count - searched).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.ASCII.GetString(buffer, 0, searched + end);
        }
        throw new InvalidDataException("A Battlelog request is too large.");
    }

    private async Task<byte[]> RespondAsync(Request? request)
    {
        // Other websites and rebound host names learn nothing, not even that this service exists.
        if (request is null || request.Origin != Origin || request.Host != "127.0.0.1:" + Port)
            return Response(404, Error("NOT_FOUND"), trusted: false);
        if (request.Method == "OPTIONS") return Response(204, null, trusted: true);
        var (status, body) = await DispatchAsync(request);
        return Response(status, body, trusted: true);
    }

    private async Task<(int Status, Action<Utf8JsonWriter> Body)> DispatchAsync(Request request)
    {
        const string statusPath = "/game/launch/status/";
        if (request.Query is not { } query) return (400, Error("ERROR_INVALID_PARAMS"));
        return (request.Method, request.Path) switch
        {
            ("GET", "/ping") => (200, Text("resp", "pong")),
            ("GET", "/version") => (200, Text("resp", CompatibilityVersion)),
            ("GET", "/game/status") => GameStatus(query),
            ("GET", _) when request.Path.StartsWith(statusPath, StringComparison.Ordinal) => await LaunchStatusAsync(request.Path[statusPath.Length..]),
            ("GET", _) => (404, Error("NOT_FOUND")),
            ("POST", "/game/launch") => BeginLaunch(query.GetValueOrDefault("offerIds", ""), query.GetValueOrDefault("cmdParams", "")),
            ("POST", "/ping/gameservers") => await PingServersAsync(query.GetValueOrDefault("ipAddrList", "")),
            _ => (405, Error("METHOD_NOT_ALLOWED"))
        };
    }

    private (int, Action<Utf8JsonWriter>) GameStatus(Dictionary<string, string> query)
    {
        var master = query.GetValueOrDefault("masterTitleId", "");
        var ids = query.GetValueOrDefault("offerIds", "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (master.Length == 0 && ids.Length == 0) return (400, Error("MISSING_ID"));
        var offers = _offers(master, ids);
        if (offers.Count == 0) return (404, Error("OFFERS_NOT_FOUND"));
        return (200, json =>
        {
            json.WriteStartObject();
            json.WriteStartArray("offers");
            foreach (var offer in offers)
            {
                Write(json, offer, "BASE_GAME");
                foreach (var expansion in offer.Expansions) Write(json, offer with { OfferId = expansion, ContentId = "", Running = false }, "PDLC");
            }
            json.WriteEndArray();
            json.WriteEndObject();
        });
    }

    /// <summary>Battlelog sorts servers and picks matches by these times, and retries the ones that come back negative.</summary>
    private async Task<(int, Action<Utf8JsonWriter>)> PingServersAsync(string list)
    {
        var servers = list.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var addresses = servers.Select(server => IPAddress.TryParse(server, out var address) && IsPublic(address) ? address : null).ToArray();
        if (servers.Length > MaximumPings || addresses.All(address => address is null)) return (400, Error("NO_VALID_ADDRESSES"));
        var times = await Task.WhenAll(addresses.Select(address => address is null ? Task.FromResult<long?>(null) : Ping(address)));
        return (200, json =>
        {
            json.WriteStartArray();
            foreach (var (server, time) in servers.Zip(times))
            {
                json.WriteStartObject();
                json.WriteString("ip", server);
                json.WriteNumber("time", time ?? -1);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        });
    }

    /// <summary>A web page must not be able to probe this computer or its local network.</summary>
    private static bool IsPublic(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes() switch
    {
        [0 or 10 or 127 or >= 224, ..] or [169, 254, ..] or [192, 168, ..] => false,
        [172, var second, ..] => second is < 16 or > 31,
        [100, var second, ..] => second is < 64 or > 127,
        _ => true
    };

    private static async Task<long?> SendPingAsync(IPAddress address)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address, s_pingTimeout);
            return reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch (PingException) { return null; }
    }

    private static void Write(Utf8JsonWriter json, EaBattlelogOffer offer, string contentType)
    {
        json.WriteStartObject();
        json.WriteString("offerId", offer.OfferId);
        json.WriteString("contentId", offer.ContentId);
        json.WriteString("displayName", offer.Title);
        json.WriteString("contentType", contentType);
        json.WriteString("state", offer.CanLaunch ? "INSTALLED" : "UNKNOWN");
        json.WriteString("playState", !offer.CanLaunch ? "NOT_PLAYABLE" : offer.Running ? "PLAYING" : "READY_TO_PLAY");
        json.WriteString("updateAvailable", "false");
        json.WriteString("localVersion", offer.Version);
        json.WriteString("softwareId", "");
        json.WriteNumber("progress", offer.CanLaunch ? 1 : 0);
        json.WriteEndObject();
    }

    private (int, Action<Utf8JsonWriter>) BeginLaunch(string offerId, string parameters)
    {
        if (offerId.Length == 0) return (400, Error("MISSING_ID"));
        if (parameters.Length == 0 || parameters.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0) return (400, Error("ERROR_INVALID_PARAMS"));
        if (_offers("", [offerId]) is not [var offer]) return (404, Error("OFFERS_NOT_FOUND"));
        if (offer.Running) return (409, Error("GAME_LAUNCH_ALREADY_PLAYING"));
        if (!offer.CanLaunch) return (500, Error("INTERNAL_SERVER_ERROR"));
        string id;
        lock (_sync)
        {
            if (_operation is { Task.IsCompleted: false }) return (409, Error("ANOTHER_REQUEST_IS_ACTIVE"));
            id = Guid.NewGuid().ToString();
            _operation = (id, Task.Run(() => _launch(offerId, parameters)));
        }
        return (202, Text("statuslink", $"http://127.0.0.1:{Port}/game/launch/status/{id}"));
    }

    private async Task<(int, Action<Utf8JsonWriter>)> LaunchStatusAsync(string id)
    {
        Task<bool> launch;
        lock (_sync)
        {
            if (_operation is not { } operation || operation.Id != id) return (403, Error("OPCODE_INVALID"));
            launch = operation.Task;
        }
        var finished = await Task.WhenAny(launch, Task.Delay(StatusWait, _lifetime.Token));
        // A pending launch is never reported as a success just to finish the request.
        if (finished != launch) return (504, Error("INTERNAL_SERVER_ERROR"));
        return (200, Text("status", launch.IsCompletedSuccessfully && launch.Result ? "GAME_LAUNCH_SUCCESS" : "GAME_LAUNCH_FAILED"));
    }

    private static Action<Utf8JsonWriter> Error(string code) => Text("error", code);
    private static Action<Utf8JsonWriter> Text(string name, string value) => json =>
    {
        json.WriteStartObject();
        json.WriteString(name, value);
        json.WriteEndObject();
    };

    private static byte[] Response(int status, Action<Utf8JsonWriter>? body, bool trusted)
    {
        using var content = new MemoryStream();
        if (body is not null)
        {
            using var json = new Utf8JsonWriter(content);
            body(json);
        }
        var header = new StringBuilder().Append("HTTP/1.1 ").Append(status).Append(' ').Append((HttpStatusCode)status)
            .Append("\r\nContent-Type: text/plain\r\nCache-Control: no-cache\r\nConnection: close\r\nContent-Length: ").Append(content.Length);
        if (trusted)
            header.Append("\r\nAccess-Control-Allow-Origin: ").Append(Origin).Append("\r\nVary: Origin")
                .Append("\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: Content-Type")
                .Append("\r\nAccess-Control-Allow-Private-Network: true");
        return [.. Encoding.ASCII.GetBytes(header.Append("\r\n\r\n").ToString()), .. content.ToArray()];
    }

    /// <summary>The port is free as soon as this returns its task. A launch that has begun keeps running.</summary>
    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _listener.Stop();
        await _accepting;
        // Every connection gives its slot back when it ends.
        for (var slot = 0; slot < MaximumClients; slot++) await _clients.WaitAsync();
        _lifetime.Dispose();
    }

    /// <param name="Query">Null when it is malformed or repeats a parameter.</param>
    private sealed record Request(string Method, string Path, Dictionary<string, string>? Query, string? Origin, string? Host)
    {
        /// <summary>Null when this is not a well-formed request.</summary>
        public static Request? Parse(string header)
        {
            var lines = header.Split("\r\n");
            if (lines[0].Split(' ') is not [var method, var target, "HTTP/1.1" or "HTTP/1.0"] ||
                target.Length > MaximumTargetLength || !target.StartsWith('/')) return null;
            var parts = target.Split('?', 2);
            return new Request(method, parts[0], ParseQuery(parts.Length > 1 ? parts[1] : ""), Header(lines, "Origin"), Header(lines, "Host"));
        }

        /// <summary>Null when the header is missing or repeated.</summary>
        private static string? Header(string[] lines, string name)
        {
            var values = lines.Skip(1).Where(line => line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)).ToArray();
            return values.Length == 1 ? values[0][(name.Length + 1)..].Trim() : null;
        }

        private static Dictionary<string, string>? ParseQuery(string query)
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (!values.TryAdd(WebUtility.UrlDecode(parts[0]), parts.Length > 1 ? WebUtility.UrlDecode(parts[1]) : "")) return null;
            }
            return values;
        }
    }
}
