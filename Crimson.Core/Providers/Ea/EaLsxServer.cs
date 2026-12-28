using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Crimson.Providers.Ea;

/// <summary>
/// Serves the EA SDK (LSX) to the running game. The session hands out the account profile and fresh auth codes, and the
/// challenge key is public, so every connection must first pass <c>isGameClient</c>: the caller proves the connecting
/// process belongs to this installation before anything is sent.
/// </summary>
public sealed class EaLsxServer : IAsyncDisposable
{
    private const int MaximumClients = 8;
    private const int MaximumDrains = 4;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TcpListener _listener;
    private readonly TcpListener _secondary;
    private readonly HashSet<string> _contentIds;
    private readonly TaskCompletionSource _gameConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly EaLsxSession _session;
    private readonly Func<IPEndPoint, IPEndPoint, bool> _isGameClient;
    private readonly object _sync = new();
    private readonly HashSet<Task> _clients = [];
    private readonly HashSet<Task> _drains = [];
    private readonly Task[] _listeners;
    private int _disposed;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public int SecondaryPort => ((IPEndPoint)_secondary.LocalEndpoint).Port;

    /// <summary>Completes once the game has passed the SDK handshake.</summary>
    public Task GameConnected => _gameConnected.Task;

    /// <summary>Completes, possibly faulted, as soon as either listener stops accepting.</summary>
    public Task Completion { get; }

    /// <param name="isGameClient">Receives the server's local endpoint and the client's remote endpoint of an accepted
    /// loopback connection; returns whether the connecting process belongs to the game.</param>
    /// <param name="contentIds">The content IDs of the installed package, any of which the game may present.</param>
    public EaLsxServer(EaSession session, EaOffer offer, EaInstalledGame installed, IEnumerable<string> contentIds,
        EaSdkServices services, Func<IPEndPoint, IPEndPoint, bool> isGameClient, int port = 3216, int secondaryPort = 3217)
    {
        if (EaTitles.Find(offer.ContentId) is not { UsesSdk: true } title)
            throw new NotSupportedException("This title's LSX protocol is not supported.");
        _contentIds = [offer.OfferId, offer.ContentId, .. contentIds];
        _session = new EaLsxSession(session, offer, title, installed, services);
        _isGameClient = isGameClient;
        _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        _secondary = new TcpListener(IPAddress.Loopback, secondaryPort) { ExclusiveAddressUse = true };
        try { _listener.Start(MaximumClients); _secondary.Start(MaximumDrains); }
        catch { _listener.Stop(); _secondary.Stop(); _lifetime.Dispose(); throw; }
        _listeners = [AcceptAsync(_listener, challenge: true), AcceptAsync(_secondary, challenge: false)];
        Completion = Task.WhenAny(_listeners).Unwrap();
    }
    private async Task AcceptAsync(TcpListener listener, bool challenge)
    {
        var clients = challenge ? _clients : _drains;
        var limit = challenge ? MaximumClients : MaximumDrains;
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(_lifetime.Token); }
                catch (SocketException) when (!_lifetime.IsCancellationRequested)
                {
                    // A client that resets before it is accepted fails only that accept.
                    continue;
                }
                // Rejected before anything is sent, so foreign processes never see a challenge or occupy a slot.
                if (!IsGameClient(client)) { client.Dispose(); continue; }
                lock (_sync)
                {
                    if (clients.Count >= limit) { client.Dispose(); continue; }
                    var task = HandleAsync(client, challenge);
                    clients.Add(task);
                    _ = task.ContinueWith(completed => { lock (_sync) clients.Remove(completed); }, TaskScheduler.Default);
                }
            }
        }
        catch (Exception error) when (_lifetime.IsCancellationRequested &&
            error is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
    private bool IsGameClient(TcpClient client)
    {
        try
        {
            return client.Client.LocalEndPoint is IPEndPoint local && client.Client.RemoteEndPoint is IPEndPoint remote &&
                _isGameClient(local, remote);
        }
        catch (SocketException) { return false; }
    }
    private async Task HandleAsync(TcpClient client, bool challenge)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                if (challenge) await ServeAsync(stream);
                else await DiscardAsync(stream);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or SocketException or OperationCanceledException or
                System.Xml.XmlException or InvalidOperationException or FormatException or CryptographicException)
            {
                // Malformed/disconnected SDK clients do not end the running game's other connections.
            }
        }
    }
    private async Task DiscardAsync(NetworkStream stream)
    {
        var buffer = new byte[1024];
        while (await stream.ReadAsync(buffer, _lifetime.Token) != 0) { }
    }
    private async Task ServeAsync(NetworkStream stream)
    {
        var frames = new Frames(stream);
        if (await AuthenticateAsync(stream, frames) is not { } codec) return;
        _gameConnected.TrySetResult();
        while (!_lifetime.IsCancellationRequested)
        {
            var packet = EaLsxProtocol.Decode(await frames.ReadAsync(_lifetime.Token), codec);
            var response = await _session.ReplyAsync(EaLsxProtocol.Parse(packet), _lifetime.Token);
            if (response is not null) await stream.WriteAsync(EaLsxProtocol.Encode(response, codec), _lifetime.Token);
        }
    }
    /// <summary>Runs the challenge handshake; returns the connection's codec key, or null when the client's proof is wrong.</summary>
    private async Task<byte[]?> AuthenticateAsync(NetworkStream stream, Frames frames)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        startup.CancelAfter(TimeSpan.FromSeconds(15));
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await stream.WriteAsync(EaLsxProtocol.Packet(new XElement("Event", new XAttribute("sender", "EALS"),
            new XElement("Challenge", new XAttribute("key", key), new XAttribute("version", "13,809,0,6322"),
                new XAttribute("build", "release"))), terminated: true), startup.Token);
        var request = EaLsxProtocol.Parse(await frames.ReadAsync(startup.Token));
        var id = (string?)request.Attribute("id");
        var proof = request.Elements().SingleOrDefault();
        if (request.Name != "Request" || proof?.Name != "ChallengeResponse" || !EaLsxProtocol.RequestId(id) ||
            !EaLsxProtocol.CheckChallenge(proof, key, _contentIds)) return null;
        var encrypted = EaLsxProtocol.EncryptChallenge((string)proof.Attribute("key")!);
        await stream.WriteAsync(EaLsxProtocol.Packet(new XElement("Response", new XAttribute("sender", "EALS"),
            new XAttribute("id", id!), new XElement("ChallengeAccepted", new XAttribute("response", encrypted))), terminated: true), startup.Token);
        return EaLsxProtocol.CodecKey(encrypted);
    }
    /// <summary>
    /// Stops both listeners and every connection. Listener and connection faults were already reported through
    /// <see cref="Completion"/> or end only their own connection, so teardown after a normal game exit never fails.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync();
        _listener.Stop(); _secondary.Stop();
        await DrainAsync(_listeners);
        Task[] clients;
        lock (_sync) clients = [.. _clients, .. _drains];
        await DrainAsync(clients);
        _lifetime.Dispose();
    }
    private static async Task DrainAsync(Task[] tasks)
    {
        try { await Task.WhenAll(tasks); }
        catch (Exception) { }
    }
    private sealed class Frames(NetworkStream stream)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _offset;
        private int _count;
        public async Task<byte[]> ReadAsync(CancellationToken ct)
        {
            using var packet = new MemoryStream();
            while (true)
            {
                if (_offset == _count)
                {
                    _count = await stream.ReadAsync(_buffer, ct);
                    _offset = 0;
                    if (_count == 0) throw new EndOfStreamException();
                }
                var end = Array.IndexOf(_buffer, (byte)0, _offset, _count - _offset);
                var count = (end < 0 ? _count : end) - _offset;
                if (packet.Length + count > 1024 * 1024) throw new InvalidDataException("An LSX frame is too large.");
                packet.Write(_buffer, _offset, count);
                _offset += count;
                if (end < 0) continue;
                _offset++;
                return packet.ToArray();
            }
        }
    }
}
